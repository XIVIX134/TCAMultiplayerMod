using System;
using System.Collections.Generic;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    // Scheduling only: canonical records and successful native application remain
    // owned by the existing world/views. A static map backlog cannot delay births
    // by a full rotation, and failed births cannot starve regular repair work.
    internal sealed class NativeViewSchedule
    {
        internal const int RegularBudget = 32, TransientBudget = 16, ChangedBudget = 16, AircraftBudget = 8;
        private sealed class Entry
        {
            internal readonly LinkedListNode<ulong> Regular, Urgent;
            internal Entry(ulong id) { Regular = new LinkedListNode<ulong>(id); Urgent = new LinkedListNode<ulong>(id); }
        }
        private readonly LinkedList<ulong> _regular = new LinkedList<ulong>();
        private readonly LinkedList<ulong> _transient = new LinkedList<ulong>();
        private readonly LinkedList<ulong> _changed = new LinkedList<ulong>();
        // Player aircraft poses reach their replicas only through native application.
        // Many moving campaign vehicles must not delay them behind the shared budget.
        private readonly LinkedList<ulong> _aircraft = new LinkedList<ulong>();
        private readonly Dictionary<ulong, Entry> _live = new Dictionary<ulong, Entry>();
        private readonly HashSet<ulong> _selected = new HashSet<ulong>();
        internal int LiveCount => _live.Count;
        internal int QueuedCount => _regular.Count + _transient.Count + _aircraft.Count + _changed.Count;

        internal void Register(ulong id)
        {
            if (_live.ContainsKey(id)) return;
            var entry = new Entry(id); _live.Add(id, entry); _regular.AddLast(entry.Regular);
        }

        internal void Pending(ulong id, WorldObjectKind kind)
        {
            if (IsTransient(kind)) Enqueue(id, _transient);
        }

        internal void Changed(ulong id, WorldObjectKind kind)
            => Enqueue(id, IsTransient(kind) ? _transient : kind == WorldObjectKind.Aircraft ? _aircraft : _changed);

        private static bool IsTransient(WorldObjectKind kind) => kind == WorldObjectKind.Bullet || kind == WorldObjectKind.Countermeasure
            || kind == WorldObjectKind.Munition || kind == WorldObjectKind.Bomblet;

        private void Enqueue(ulong id, LinkedList<ulong> queue)
        {
            if (_live.TryGetValue(id, out var entry) && entry.Urgent.List == null) queue.AddLast(entry.Urgent);
        }

        internal void Remove(ulong id)
        {
            if (!_live.TryGetValue(id, out var entry)) return;
            entry.Regular.List?.Remove(entry.Regular); entry.Urgent.List?.Remove(entry.Urgent);
            _live.Remove(id);
        }

        internal void Collect(List<ulong> batch)
        {
            batch.Clear(); _selected.Clear();
            TakePriority(_transient, TransientBudget, batch);
            int changed = TakePriority(_aircraft, AircraftBudget, batch) + TakePriority(_changed, ChangedBudget, batch);
            int regular = Math.Min(Math.Max(0, RegularBudget - changed), _regular.Count);
            for (int i = 0; i < regular; i++)
            {
                var node = _regular.First;
                ulong id = node.Value;
                _regular.RemoveFirst(); _regular.AddLast(node);
                if (_selected.Add(id)) batch.Add(id);
            }
        }

        private int TakePriority(LinkedList<ulong> queue, int budget, List<ulong> batch)
        {
            int taken = Math.Min(budget, queue.Count);
            for (int i = 0; i < taken; i++)
            {
                ulong id = queue.First.Value; queue.RemoveFirst();
                if (_selected.Add(id)) batch.Add(id);
            }
            return taken;
        }

        internal void Clear()
        { _regular.Clear(); _transient.Clear(); _aircraft.Clear(); _changed.Clear(); _live.Clear(); _selected.Clear(); }
    }

    internal sealed partial class NativeWorldReplication : IDisposable
    {
        private sealed class View
        {
            internal WorldRecord Record;
            internal Component Native;
            internal uint AppliedVersion;
            internal uint AppliedMotionVersion;
            internal uint LastEffect;
            internal uint PendingEffect;
            internal double EffectRetryUntil;
            internal float LastAttempt;
            internal float FirstFailure = -1;
            internal NativeApplicationState Application = new NativeApplicationState();
            internal bool ApplicationDeferred, NativeMismatch;
            internal uint NativeLoadoutEpoch;
            internal float LastErrorAt = float.NegativeInfinity, LastFaultAt = float.NegativeInfinity;
        }
        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly RemoteAircraftManager _remotes;
        private readonly CampaignEntityStateManager _campaign;
        private readonly CampaignPvEManager _campaignRuntime;
        private ulong _missionObject;
        private readonly FloatingOriginService _origin;
        private readonly Func<UniAircraft> _localAircraft;
        private readonly Func<uint, UniAircraft> _localAircraftForLife;
        private readonly WorldSyncChannel _states;
        private readonly WorldInputChannel _inputs;
        private readonly Dictionary<ulong, ulong> _playerObjects = new Dictionary<ulong, ulong>();
        private readonly HashSet<(ulong Peer, uint Life)> _pendingAircraftStreams = new HashSet<(ulong, uint)>();
        // Host time of each actor's last accepted pose. Shots and input coverage also
        // republish the actor, so its record capture time cannot bound pose travel.
        private readonly Dictionary<ulong, double> _poseAcceptedAt = new Dictionary<ulong, double>();
        private readonly AircraftPoseHistory _poseHistory = new AircraftPoseHistory();
        private float _lastCoverageFailureLog = float.NegativeInfinity;
        private readonly Dictionary<uint, ulong> _campaignObjects = new Dictionary<uint, ulong>();
        private readonly Dictionary<ulong, View> _views = new Dictionary<ulong, View>();
        private readonly NativeViewSchedule _viewSchedule = new NativeViewSchedule();
        private readonly List<ulong> _nativeViewBatch = new List<ulong>(NativeViewSchedule.RegularBudget + NativeViewSchedule.TransientBudget);
        private readonly List<ulong> _nativeRetryBatch = new List<ulong>(NativeViewSchedule.RegularBudget + NativeViewSchedule.TransientBudget);
        internal long NativeChecks { get; private set; }
        internal long NativeMismatches { get; private set; }
        internal long NativeRepairs { get; private set; }
        private readonly Dictionary<ulong, Target> _targets = new Dictionary<ulong, Target>();
        private readonly Dictionary<Target, ulong> _targetIds = new Dictionary<Target, ulong>();
        private readonly Dictionary<ulong, ulong> _actorOwners = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, double> _retireAt = new Dictionary<ulong, double>();
        private readonly List<ulong> _scratch = new List<ulong>();
        private float _nextDiagnostics;
        private uint _confirmedLocalLife;
        private bool _disposed;
        internal event Action<string> Fault;
        internal event Func<ulong, Target, bool, bool> RadarState;
        internal event Action<uint> LocalAircraftLossConfirmed;
        internal WorldScope Scope => _states.World.Scope;
        internal ReplicatedWorld World => _states.World;
        internal bool Active => !_disposed && Scope.IsValid;
        internal int NativeObjectCount => _targets.Count;
        internal double GetHostTime() => _inputs != null && _inputs.HasClock ? _inputs.HostTime : 0.0;
        internal double GetRoundTripSeconds() => _inputs != null && !_session.IsHost ? _inputs.RoundTripSeconds : 0.0;

        internal NativeWorldReplication(GameSession session, ConnectionManager connection,
            RemoteAircraftManager remotes, CampaignEntityStateManager campaign,
            FloatingOriginService origin, Func<UniAircraft> localAircraft, CampaignPvEManager campaignRuntime,
            Func<uint, UniAircraft> localAircraftForLife = null)
        {
            _session = session; _connection = connection; _remotes = remotes;
            _campaign = campaign; _origin = origin; _localAircraft = localAircraft;
            _localAircraftForLife = localAircraftForLife ?? (_ => localAircraft());
            _campaignRuntime = campaignRuntime;
            RebuildLivingCampaignBody = RebuildCampaignBody;
            _inputs = new WorldInputChannel(session, connection, default);
            _inputs.LocalSubmissionBlocked = () => LocalRepairPending?.Invoke() == true;
            _states = new WorldSyncChannel(session, connection, default, () => _inputs.HostTime);
            Func<double> hostClock = () => _inputs.HasClock ? _inputs.HostTime : 0.0;
            _remotes?.SetHostClock(hostClock);
            _campaign?.SetHostClock(hostClock);
            _inputs.Command += OnCommand;
            _inputs.PoseCommand += AcceptAircraftPose;
            _inputs.CoverageChanged += PublishAircraftInputCoverage;
            _inputs.Accepted += OnWorldInputAccepted;
            _states.World.Changed += OnRecord;
            _states.World.Removed += OnRemoved;
            _campaign.PublishWorldState = CaptureCampaignState;
            _campaign.CollectInterestAnchors = CollectCampaignInterestAnchors;
            _campaignRuntime.PublishWorldSnapshot = CaptureCampaignSnapshot;
            InitializeCombat();
            InitializeAmmoBelts();
        }

        internal void OnStateChanged(GameState state)
        {
            if (state == GameState.Loading)
                Reset(new WorldScope(_session.SessionId, _session.MatchId));
            else if (state == GameState.ReturningToLobby || state == GameState.Disconnected)
                Reset(default);
        }

        private void Reset(WorldScope scope)
        {
            _joinBaseline = null;
            ResetAirfieldRepair();
            ResetCombat();
            ResetAmmoBelts();
            _inputs.Reset(scope);
            _states.Reset(scope);
            _nativeInputCoverage?.Reset();
            _restoringActors?.Clear();
            _playerObjects.Clear(); _pendingAircraftStreams.Clear(); _poseAcceptedAt?.Clear(); _poseHistory?.Clear(); _campaignObjects.Clear(); _views.Clear(); _viewSchedule.Clear(); _nativeViewBatch.Clear();
            _nativeRetryBatch.Clear(); NativeChecks = NativeMismatches = NativeRepairs = 0;
            _targets.Clear(); _targetIds.Clear(); _retireAt.Clear();
            _actorOwners.Clear();
            _missionObject = 0;
            _scoreObject = 0; _lastScoreState = null; _nextScorePublish = 0;
            Airmanship.Clear(); _airmanshipAccumDt = 0f;
            _confirmedLocalLife = 0;
        }

        internal void SubmitAircraft(AircraftStatePacket state)
        {
            if (!Active || _session.RestoreAircraftOnJoin) return;
            var player = _session.GetLocalPlayer();
            bool includeIdentity = _session.IsHost || player == null || _confirmedLocalLife != player.LifeId;
            string belt = includeIdentity ? (_localAircraft()?.FireControl?.Gun?.AmmoBelt?.GetName() ?? "") : "";
            _inputs.SubmitAircraftPose(state, belt, includeIdentity);
        }

        internal void SubmitEndSortie() => _inputs.Submit(WorldInputKind.EndSortie, Array.Empty<byte>());
        internal bool IsLossConfirmed(ulong peer, uint life) => _reportedDeaths.Contains((peer, life));

        private void AcceptEndSortie(ulong peer, WorldInput input)
        {
            if (!_session.IsCampaignPvE || input.Payload.Length != 0)
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            _reportedDeaths.Add((peer, input.Life));
            _session.EndPlayerLife(peer);
            if (peer != _session.LocalPeerId) _remotes.RemovePeerForLife(peer, input.Life);
            if (_playerObjects.TryGetValue(peer, out ulong id))
            { World.Remove(Scope, id); _playerObjects.Remove(peer); }
        }

        internal void FixedUpdate()
        {
            if (_disposed || !Active || !_session.IsHost || !IsFlightPhase(_session.StateMachine.CurrentState)) return;
            RecordAircraftPoseHistory();
        }

        internal void Update(float deltaTime)
        {
            if (_disposed) return;
            // A failing coverage publisher keeps its item queued and retries each
            // frame. It must not also stop authoritative delivery to every peer.
            try { _inputs.Update(); }
            catch (Exception ex)
            {
                if (Time.unscaledTime - _lastCoverageFailureLog > 5)
                { _lastCoverageFailureLog = Time.unscaledTime; Log.Error("WORLD", "Input coverage publication failed: " + ex); }
            }
            _states.Update(deltaTime);
            if (!Active || !IsFlightPhase(_session.StateMachine.CurrentState)) return;
            if (_session.IsHost && _inputs.HostTime >= _nextScorePublish)
            { _nextScorePublish = _inputs.HostTime + 1; CaptureScoreState(); }
            UpdateNativeViews();
            StepRemoteCriticalDamage(deltaTime);
            UpdateCombat();
            UpdateAirfieldRepair();
            UpdateAmmoBelts();
            TickAirmanship(deltaTime);
        }

        private static bool IsFlightPhase(GameState state) => state == GameState.Spawning
            || state == GameState.InGame || state == GameState.Respawning || state == GameState.CatchingUp;

        private void OnCommand(ulong peer, WorldInput input)
        {
            if ((input.Kind == WorldInputKind.GunShot || input.Kind == WorldInputKind.Countermeasure
                || input.Kind == WorldInputKind.MunitionRelease || input.Kind == WorldInputKind.Rearm
                || input.Kind == WorldInputKind.AirfieldRepair)
                && !IsNativeAircraftCommandReady(peer, input))
            {
                _inputs.Reject(peer, input, WorldInputRejection.NotReady);
                return;
            }
            if (input.Kind == WorldInputKind.AircraftPose) AcceptAircraft(peer, input);
            else if (input.Kind == WorldInputKind.Countermeasure) { Airmanship.RecordActivity(peer, input.Life); AcceptCountermeasure(peer, input); }
            else if (input.Kind == WorldInputKind.GunShot) { Airmanship.RecordActivity(peer, input.Life); AcceptGunShot(peer, input); }
            else if (input.Kind == WorldInputKind.MunitionRelease) { Airmanship.RecordActivity(peer, input.Life); AcceptRelease(peer, input); }
            else if (input.Kind == WorldInputKind.Rearm) AcceptCurrentAircraftRearm(peer, input);
            else if (input.Kind == WorldInputKind.AirfieldRepair) AcceptAirfieldRepair(peer, input);
            else if (input.Kind == WorldInputKind.EndSortie) AcceptEndSortie(peer, input);
            else if (input.Kind == WorldInputKind.EnvironmentalHit) AcceptEnvironmentDamage(peer, input);
            else _inputs.Reject(peer, input, WorldInputRejection.NotReady);
        }

        private void AcceptAircraft(ulong peer, WorldInput input)
        {
            if (!AmmoBeltAircraftRequest.TryDeserialize(input.Payload, out var packet, out var requestedBelt))
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            AcceptAircraftPose(peer, input, packet, requestedBelt);
        }

        private static WorldActorState ReadCachedActor(WorldRecord record)
        {
            if (record == null) return null;
            if (record.CachedParsed is WorldActorState cached) return cached;
            var parsed = WorldActorState.Deserialize(record.Payload);
            if (parsed != null) record.CachedParsed = parsed;
            return parsed;
        }

        private static CampaignEntityStatePacket ReadCachedCampaign(WorldRecord record)
        {
            if (record == null) return default;
            if (record.CachedParsed is CampaignEntityStatePacket cached) return cached;
            var parsed = PacketSerializer.DeserializeCampaignEntityState(record.Payload);
            if (parsed.EntityId != 0) record.CachedParsed = parsed;
            return parsed;
        }

        private void CollectCampaignInterestAnchors(List<Vector3> positions, HashSet<Target> priorityTargets)
        {
            if (!_session.IsHost) return;
            var local = _localAircraft?.Invoke();
            if (!ReferenceEquals(local, null) && local != null)
            {
                positions.Add(local.transform.position);
                var locked = local.Radar?.IsLocked == true ? local.Radar.LockedTarget : null;
                if (locked != null) priorityTargets.Add(locked);
            }
            foreach (ulong peer in _playerObjects.Keys)
            {
                if (peer == _session.LocalPeerId) continue;
                var remote = _remotes?.GetAircraft(peer);
                if (ReferenceEquals(remote, null) || remote == null) continue;
                positions.Add(remote.transform.position);
                var locked = remote.Radar?.IsLocked == true ? remote.Radar.LockedTarget : null;
                if (locked != null) priorityTargets.Add(locked);
            }
            // Any unit actively targeted by an in-flight host missile stays full-rate Near.
            foreach (var munition in _munitions.Values)
            {
                if (munition.Ended || munition.State == null || munition.State.Target == 0) continue;
                var target = ResolveTarget(munition.State.Target);
                if (target != null) priorityTargets.Add(target);
            }
        }

        private void AcceptAircraftPose(ulong peer, WorldInput input, AircraftStatePacket packet, string requestedBelt)
        {
            var player = _session.GetPlayer(peer);
            if (packet.PlayerId != peer || player == null || !ValidPose(packet))
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            WorldRecord canonical = null;
            if (_playerObjects.TryGetValue(peer, out ulong existing)) World.Objects.TryGetValue(existing, out canonical);
            if (!TrySelectAircraftState(canonical, player, input.Scope, input.Life, ref packet, out var actor))
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            string type = packet.AircraftType;
            bool newStream = _pendingAircraftStreams.Contains((peer, input.Life));
            if (!TryPrepareAircraftMotion(canonical, input.Life, newStream, ref packet))
            { _inputs.Reject(peer, input, WorldInputRejection.Duplicate); return; }
            bool existingLife = canonical != null && canonical.Life == input.Life;
            // The host's own pose comes from its native flight model. Native
            // repair gates that publisher separately; this is replica recovery.
            if (existingLife && peer != _session.LocalPeerId && !RestoreHostAircraft(canonical)) return;
            if (!_playerObjects.ContainsKey(peer) && peer != _session.LocalPeerId)
            {
                // Materialize the first aircraft before reading its native ammunition.
                // Its first canonical record starts at version one. Preserve the
                // owner's simulation clock: rigidbody velocity is per simulation second.
                var initial = packet; initial.SequenceNumber = 1;
                _remotes.HandleStatePacket(peer, initial);
            }
            if (!existingLife && !InitializeAircraftAmmoBelt(peer, requestedBelt))
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            // Reuse this life's canonical loadout/epoch, stores and belt state.
            // F8 selections describe the next life, not a rearm of this aircraft.
            actor.Motion = packet; actor.Alive = player.IsAlive;
            CaptureAmmo(peer, actor);
            double hostNow = _inputs.HostTime;
            // Preserve the sender's synchronized capture instant (clamped strictly to
            // [hostNow - 0.5, hostNow]) so both Host and remote peers know exact true
            // end-to-end sample age without trusting forged future or stale timestamps.
            double captureTime = (peer != _session.LocalPeerId
                && !double.IsNaN(input.HostTime) && !double.IsInfinity(input.HostTime)
                && input.HostTime >= hostNow - 0.5 && input.HostTime <= hostNow)
                ? input.HostTime
                : hostNow;
            if (_playerObjects.TryGetValue(peer, out ulong id) && World.Objects.TryGetValue(id, out var old))
            {
                if (old.Life != input.Life)
                { World.Remove(Scope, id); _playerObjects.Remove(peer); }
                else
                {
                    var previous = ReadCachedActor(old);
                    double since = _poseAcceptedAt != null && _poseAcceptedAt.TryGetValue(id, out double accepted) ? accepted : old.CapturedAt;
                    if (!PoseTravelAllowed(hostNow - since, previous.Motion, packet))
                    { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
                    World.UpdateOwned(id, actor.Serialize(), captureTime, actor);
                }
            }
            if (!_playerObjects.ContainsKey(peer))
                _playerObjects[peer] = World.CreateOwned(WorldObjectKind.Aircraft, peer, input.Life, type, actor.Serialize(), captureTime, actor).Id;
            if (_poseAcceptedAt != null) _poseAcceptedAt[_playerObjects[peer]] = hostNow;
            _pendingAircraftStreams.Remove((peer, input.Life));
            player.AwaitingFirstAircraft = false;
            if (peer != _session.LocalPeerId)
                WithActiveAircraftSelection(player, type, actor.Loadout,
                    () => _remotes.HandleWorldStatePacket(World.Objects[_playerObjects[peer]], packet));
            var aircraft = peer == _session.LocalPeerId ? _localAircraft() : _remotes.GetAircraft(peer);
            if (!ReferenceEquals(aircraft, null) && aircraft != null) BindTarget(_playerObjects[peer], aircraft.Target);
        }

        internal static bool TrySelectAircraftState(WorldRecord canonical, PlayerInfo player, WorldScope scope,
            uint life, ref AircraftStatePacket packet, out WorldActorState actor)
        {
            actor = null;
            if (!scope.IsValid || player == null || life == 0 || player.LifeId != life
                || packet.PlayerId != player.PeerId || !player.IsAlive || player.IsAwaitingRespawn) return false;
            if (canonical != null && (!canonical.Scope.Equals(scope) || canonical.Kind != WorldObjectKind.Aircraft
                || canonical.Owner != player.PeerId)) return false;
            bool existingLife = canonical != null && canonical.Life == life;
            if (existingLife)
            {
                var cached = ReadCachedActor(canonical);
                if (cached == null || !cached.Alive || cached.Motion.PlayerId != player.PeerId
                    || string.IsNullOrWhiteSpace(canonical.Archetype)) return false;
                // Clone before caller mutates Motion/Ammo so canonical.CachedParsed stays immutable.
                actor = cached.ShallowClone();
            }
            string expected = existingLife ? canonical.Archetype : player.SelectedAircraft;
            string type = string.IsNullOrWhiteSpace(packet.AircraftType) ? expected : packet.AircraftType;
            if (string.IsNullOrWhiteSpace(type) || (!string.IsNullOrEmpty(expected)
                && !string.Equals(type, expected, StringComparison.OrdinalIgnoreCase))) return false;
            packet.AircraftType = existingLife ? canonical.Archetype : type;
            if (!existingLife) actor = new WorldActorState { Alive = player.IsAlive,
                LoadoutEpoch = player.LoadoutEpoch, Loadout = player.SelectedLoadout };
            return true;
        }

        // The native spawner still reads PlayerInfo selections.
        // Supply current-life values only for their synchronous call; never publish
        // canonical actor state over the player's queued next-spawn preferences.
        internal static void WithActiveAircraftSelection(PlayerInfo player, string aircraft, string loadout, Action apply)
        {
            string queuedAircraft = player.SelectedAircraft, queuedLoadout = player.SelectedLoadout;
            player.SelectedAircraft = aircraft; player.SelectedLoadout = loadout;
            try { apply(); }
            finally { player.SelectedAircraft = queuedAircraft; player.SelectedLoadout = queuedLoadout; }
        }

        private void AcceptCurrentAircraftRearm(ulong peer, WorldInput input)
        {
            if (!_playerObjects.TryGetValue(peer, out ulong id) || !World.Objects.TryGetValue(id, out var record)
                || record.Life != input.Life || !record.Scope.Equals(input.Scope))
            { _inputs.Reject(peer, input, WorldInputRejection.NotReady); return; }
            var actor = WorldActorState.Deserialize(record.Payload);
            var player = _session.GetPlayer(peer);
            if (actor == null || player == null || record.Owner != peer || record.Kind != WorldObjectKind.Aircraft)
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            AcceptRearm(peer, input);
        }

        // Within canonical actor payloads, Motion.SequenceNumber is a host-issued
        // stream marker. WorldRecord.Version orders replicas; WorldInput.Sequence
        // orders owner commands. No clock/velocity rescaling or new life is needed.
        // Anti-teleport bound measured from the previous accepted pose, not from the
        // actor record's latest republication (shots, ammo and coverage refresh it).
        internal static bool PoseTravelAllowed(double secondsSinceAcceptedPose, AircraftStatePacket previous, AircraftStatePacket next)
        {
            double maxStep = 100 + 2000 * Math.Max(.05, secondsSinceAcceptedPose);
            double dx = next.PosX - previous.PosX, dy = next.PosY - previous.PosY, dz = next.PosZ - previous.PosZ;
            return dx * dx + dy * dy + dz * dz <= maxStep * maxStep;
        }

        internal static bool TryPrepareAircraftMotion(WorldRecord previous, uint life, bool newStream, ref AircraftStatePacket motion)
        {
            if (float.IsNaN(motion.Timestamp) || float.IsInfinity(motion.Timestamp) || motion.Timestamp < 0) return false;
            if (previous == null || previous.Life != life) { motion.SequenceNumber = 1; return true; }
            var actor = ReadCachedActor(previous);
            if (actor == null || actor.Motion.PlayerId != motion.PlayerId) return false;
            if (!newStream && motion.Timestamp <= actor.Motion.Timestamp) return false;
            uint stream = actor.Motion.SequenceNumber;
            if (newStream) { unchecked { stream++; } }
            motion.SequenceNumber = stream == 0 ? 1u : stream;
            return true;
        }

        private static bool ValidPose(AircraftStatePacket state)
        {
            double rotationLength = state.RotX * state.RotX + state.RotY * state.RotY + state.RotZ * state.RotZ + state.RotW * state.RotW;
            return FinitePosition(state.PosX) && FinitePosition(state.PosY) && FinitePosition(state.PosZ)
                && FinitePosition(rotationLength) && rotationLength > .5 && rotationLength < 1.5
                && FinitePosition(state.VelX) && FinitePosition(state.VelY) && FinitePosition(state.VelZ)
                && Math.Abs(state.VelX) < 5000 && Math.Abs(state.VelY) < 5000 && Math.Abs(state.VelZ) < 5000
                && !float.IsNaN(state.Timestamp) && !float.IsInfinity(state.Timestamp);
        }

        private static bool FinitePosition(double value) => !double.IsNaN(value) && !double.IsInfinity(value) && Math.Abs(value) < 1e9;

        private void CaptureCampaignState(CampaignEntityStatePacket packet, Target target)
        {
            if (!Active || !_session.IsHost || !IsFlightPhase(_session.StateMachine.CurrentState)) return;
            if (!packet.IsAlive && _campaignObjects.TryGetValue(packet.EntityId, out ulong endingId)
                && World.Objects.TryGetValue(endingId, out var previous))
            {
                _damageBodies.TryGetValue(endingId, out var endingBody);
                // Native destruction can remove the component before the next
                // campaign capture. The shared body's cached primary still has
                // trustworthy managed damage fields, just as for player death.
                if (endingBody != null && !ReferenceEquals(endingBody.Primary, null) && endingBody.Primary.IsDestroyed)
                {
                    CaptureDamage(endingBody, endingBody.Primary);
                    packet.Destroyed = true;
                }
                if (endingBody == null || endingBody.Root == null)
                {
                    // The native adapter's missing-root fallback has no pose or
                    // coalition. Preserve the last shared authoritative identity
                    // and location instead of publishing origin/blue defaults.
                    var saved = PacketSerializer.DeserializeCampaignEntityState(previous.Payload);
                    packet.Coalition = saved.Coalition;
                    packet.PosX = saved.PosX; packet.PosY = saved.PosY; packet.PosZ = saved.PosZ;
                    packet.RotX = saved.RotX; packet.RotY = saved.RotY; packet.RotZ = saved.RotZ; packet.RotW = saved.RotW;
                    packet.VelX = saved.VelX; packet.VelY = saved.VelY; packet.VelZ = saved.VelZ;
                    packet.AngVelX = saved.AngVelX; packet.AngVelY = saved.AngVelY; packet.AngVelZ = saved.AngVelZ;
                }
            }
            if (!_campaignObjects.TryGetValue(packet.EntityId, out ulong id))
            {
                if (!packet.IsAlive || string.IsNullOrWhiteSpace(packet.DataName)) return;
                var kind = packet.EntityType == CampaignEntityStatePacket.EntityTypeVehicle
                    ? WorldObjectKind.Vehicle : WorldObjectKind.CampaignAircraft;
                id = World.CreateOwned(kind, _session.LocalPeerId, 0, packet.DataName,
                    PacketSerializer.SerializeCampaignEntityState(packet), cachedParsed: packet).Id;
                _campaignObjects[packet.EntityId] = id;
            }
            else if (World.Objects.ContainsKey(id))
            {
                var record = World.UpdateOwned(id, PacketSerializer.SerializeCampaignEntityState(packet), cachedParsed: packet);
                if (!packet.IsAlive)
                {
                    _states.SendRecordReliably(record);
                    // Keep final campaign state for late arrivals until this match ends.
                    _retireAt.Remove(id);
                }
            }
            if (target != null) BindTarget(id, target);
        }

        private void CaptureCampaignSnapshot(CampaignRuntimeSnapshotPacket snapshot)
        {
            if (!Active || !_session.IsHost) return;
            byte[] payload = PacketSerializer.SerializeCampaignRuntimeSnapshot(snapshot);
            if (_missionObject == 0)
                _missionObject = World.Create(WorldObjectKind.CampaignState, _session.LocalPeerId, 0, "campaign-runtime", payload).Id;
            else World.Update(_missionObject, payload);
        }

        private void OnRecord(WorldRecord record)
        {
            if (_session.IsHost) return;
            if (record.Kind == WorldObjectKind.Aircraft && record.Owner == _session.LocalPeerId && record.Life != 0)
                _confirmedLocalLife = record.Life;
            ObserveAuthoritativeInputCoverage(record);
            if (!_views.TryGetValue(record.Id, out var view))
            {
                _views[record.Id] = view = new View();
                _viewSchedule.Register(record.Id);
            }
            ObserveRearmSelection(_session.GetPlayer(record.Owner), view.Record, record);
            view.Record = record;
            _viewSchedule.Changed(record.Id, record.Kind);
        }

        private void UpdateNativeViews()
        {
            if (_session.IsHost)
            {
                UpdatePlayerWorldLifetimes();
                _scratch.Clear();
                foreach (var pair in _retireAt) if (_inputs.HostTime >= pair.Value) _scratch.Add(pair.Key);
                foreach (ulong id in _scratch) { World.Remove(Scope, id); _retireAt.Remove(id); }
            }
            else
            {
                _viewSchedule.Collect(_nativeViewBatch);
                _nativeRetryBatch.Clear();
                int materializations = 0;
                for (int index = 0; index < _nativeViewBatch.Count; index++)
                {
                    ulong id = _nativeViewBatch[index];
                    if (!_views.TryGetValue(id, out var view)) continue;
                    float now = Time.unscaledTime;
                    if (!view.Application.ShouldAttempt(view.Record.Version, now))
                    {
                        // Keep live 60 Hz remote aircraft motion streaming even while a slow
                        // sub-aspect (e.g., an unspawned radar target) defers canonical verification.
                        TryFeedRemoteAircraftMotion(view);
                        if (!view.Application.IsVerified(view.Record.Version)) _viewSchedule.Pending(id, view.Record.Kind);
                        continue;
                    }
                    bool missing = view.Native == null;
                    bool heavy = view.Record.Kind == WorldObjectKind.Aircraft || view.Record.Kind == WorldObjectKind.CampaignAircraft
                        || view.Record.Kind == WorldObjectKind.Vehicle;
                    bool birth = missing && heavy && RequiresNativeBirth(view.Record);
                    if (birth && (materializations >= 1 || now - view.LastAttempt < .1f))
                    { _viewSchedule.Pending(id, view.Record.Kind); continue; }
                    if (birth) materializations++;
                    view.LastAttempt = now;
                    bool applied = ApplyAndVerify(view, now);
                    if (!_views.TryGetValue(id, out var current) || !ReferenceEquals(current, view)) continue;
                    if (applied) continue;
                    _nativeRetryBatch.Add(id);
                    if (view.Application.Deferred || view.Application.FailureSince < 0) continue;
                    if (now - view.Application.FailureSince > 30 && now - view.LastFaultAt > 30)
                    {
                        view.LastFaultAt = now;
                        Log.Warning("WORLD", $"Native application remains pending: kind={view.Record.Kind} id={id} version={view.Record.Version} life={view.Record.Life}");
                        Fault?.Invoke($"Your game could not restore {view.Record.Archetype}. Reconnect to try again.");
                        break;
                    }
                }
                foreach (ulong id in _nativeRetryBatch)
                    if (_views.TryGetValue(id, out var view)) _viewSchedule.Pending(id, view.Record.Kind);
            }
            if (Time.unscaledTime >= _nextDiagnostics)
            {
                _nextDiagnostics = Time.unscaledTime + 5;
                Log.Info("WORLD", $"match={Scope.Match} objects={World.Objects.Count} targets={_targets.Count} "
                    + $"repairs={_states.RepairRecordsRequested} deltas={_states.DeltasSent} batches={_states.BatchesSent} "
                    + $"inputRejected={_inputs.RejectedInputs} "
                    + $"nativeChecks={NativeChecks} nativeMismatches={NativeMismatches} nativeRepairs={NativeRepairs}");
            }
        }

        private static bool RequiresNativeBirth(WorldRecord record)
        {
            if (record.Kind == WorldObjectKind.Aircraft) return ReadCachedActor(record)?.Alive == true;
            try
            {
                var state = ReadCachedCampaign(record);
                return state.EntityId != 0 && state.IsAlive;
            }
            catch (System.IO.IOException) { return false; }
            catch (ArgumentException) { return false; }
            catch (FormatException) { return false; }
        }

        private bool ApplyAndVerify(View view, double now)
        {
            var attempted = view.Record;
            if (!IsCurrentView(view, attempted)) return false;
            view.ApplicationDeferred = false; view.NativeMismatch = false;
            bool verified = TryApply(view);
            if (!IsCurrentView(view, attempted)) return false;
            bool deferred = view.ApplicationDeferred || (!verified && !_inputs.HasClock);
            int mismatches = view.Application.Mismatches, repairs = view.Application.Repairs;
            view.Application.Complete(attempted.Version, verified, deferred, view.NativeMismatch, now);
            NativeChecks++;
            NativeMismatches += view.Application.Mismatches - mismatches;
            NativeRepairs += view.Application.Repairs - repairs;
            if (view.Application.IsVerified(attempted.Version))
            { view.AppliedVersion = attempted.Version; view.FirstFailure = -1; return true; }
            view.FirstFailure = (float)view.Application.FailureSince;
            return false;
        }

        private bool IsCurrentView(View view, WorldRecord record)
            => !_disposed && record != null && record.Scope.Equals(Scope)
                && _views.TryGetValue(record.Id, out var current) && ReferenceEquals(current, view)
                && ReferenceEquals(view.Record, record) && World.Objects.TryGetValue(record.Id, out var canonical)
                && ReferenceEquals(canonical, record);

        private bool RebuildCampaignBody(WorldRecord record)
        {
            if (_session.IsHost || !Active || record == null || !record.Scope.Equals(Scope)
                || (record.Kind != WorldObjectKind.Vehicle && record.Kind != WorldObjectKind.CampaignAircraft)
                || !World.Objects.TryGetValue(record.Id, out var current) || !ReferenceEquals(current, record)) return false;
            var packet = PacketSerializer.DeserializeCampaignEntityState(record.Payload);
            if (packet.EntityId == 0 || !packet.IsAlive) return false;
            _targets.TryGetValue(record.Id, out var target);
            if (!_campaign.InvalidateClientReplicaForRepair(packet.EntityId, target)) return false;
            ForgetDamage(record.Id); _targets.Remove(record.Id);
            if (_views.TryGetValue(record.Id, out var view))
            {
                view.Native = null; view.AppliedVersion = 0; view.NativeLoadoutEpoch = 0;
                view.Application.Invalidate(); _viewSchedule.Changed(record.Id, record.Kind);
            }
            return true;
        }

        internal void UpdatePlayerWorldLifetimes()
        {
            if (!_session.IsHost) return;
            _scratch.Clear();
            foreach (var pair in _playerObjects)
            {
                var player = _session.GetPlayer(pair.Key);
                if (player == null || !World.Objects.TryGetValue(pair.Value, out var record) || player.LifeId != record.Life)
                { _scratch.Add(pair.Key); continue; }
                if (player.IsAlive) RestoreHostAircraft(record);
                if (!player.IsAlive && IsLossConfirmed(pair.Key, player.LifeId))
                {
                    var dead = WorldActorState.Deserialize(record.Payload);
                    if (dead.Alive)
                    {
                        dead.Alive = false;
                        _states.SendRecordReliably(World.Update(record.Id, dead.Serialize()));
                    }
                }
            }
            // A final Damage record still depends on its actor and bound native
            // body. A five-second removal could overtake that record and make a
            // surviving owner husk impossible to repair. Keep the current life's
            // canonical records until its replacement or membership removal.
            // This remains bounded to one actor/damage pair per retained player.
            foreach (ulong peer in _scratch)
            { World.Remove(Scope, _playerObjects[peer]); _playerObjects.Remove(peer); }
        }

        private bool TryBindLocalDamageBody(WorldRecord actor)
        {
            if (!Active || actor == null || actor.Kind != WorldObjectKind.Aircraft || !actor.Scope.Equals(Scope)
                || actor.Owner != _session.LocalPeerId || actor.Life == 0
                || actor.Life != _session.GetLocalPlayer()?.LifeId) return false;
            var aircraft = _localAircraftForLife?.Invoke(actor.Life);
            if (ReferenceEquals(aircraft, null) || aircraft == null || aircraft.Target == null
                || !string.Equals(aircraft.Data?.Name, actor.Archetype, StringComparison.OrdinalIgnoreCase)) return false;
            // Score/lifecycle delivery may precede this aircraft's first world
            // record. The existing SpawnManager husk retains the exact local
            // instance; it is still a valid target for same-life native damage.
            BindTarget(actor.Id, aircraft.Target);
            return _damageBodies.ContainsKey(actor.Id);
        }

        private static bool DeferNativeApplication(View view)
        {
            view.ApplicationDeferred = true;
            return false;
        }

        private static void MarkNativeMismatch(View view)
        {
            if (view.Application != null && view.Application.IsVerified(view.Record.Version))
                view.NativeMismatch = true;
        }

        private bool TryApply(View view)
        {
            try
            {
                var record = view.Record;
                if (record.Kind == WorldObjectKind.Scores) return ApplyScores(view);
                if (record.Kind == WorldObjectKind.CampaignState)
                {
                    CampaignRuntimeSnapshotPacket snapshot;
                    if (record.CachedParsed is CampaignRuntimeSnapshotPacket cachedSnap) snapshot = cachedSnap;
                    else
                    {
                        snapshot = PacketSerializer.DeserializeCampaignRuntimeSnapshot(record.Payload);
                        record.CachedParsed = snapshot;
                    }
                    if (!_campaignRuntime.WorldSnapshotMatches(snapshot)) MarkNativeMismatch(view);
                    if (!_campaignRuntime.EnsureWorldSnapshot(snapshot)) return false;
                    view.AppliedVersion = record.Version;
                    return true;
                }
                if (record.Kind == WorldObjectKind.Countermeasure) return ApplyCountermeasure(view);
                if (record.Kind == WorldObjectKind.Bullet) return ApplyBullet(view);
                if (record.Kind == WorldObjectKind.Munition || record.Kind == WorldObjectKind.Bomblet) return ApplyMunition(view);
                if (record.Kind == WorldObjectKind.Damage) return ApplyDamageState(view);
                if (record.Kind == WorldObjectKind.MapChange) return ApplyMapState(view);
                if (record.Kind == WorldObjectKind.Aircraft) return ApplyAircraft(view);
                if (record.Kind == WorldObjectKind.Vehicle || record.Kind == WorldObjectKind.CampaignAircraft)
                {
                    var packet = ReadCachedCampaign(record);
                    if (packet.EntityId == 0) return false;
                    packet.DataName = record.Archetype;
                    if (!(packet.IsAlive ? _campaign.ClientReplicaMatches(packet.EntityId) : _campaign.TerminalClientReplicaMatches(packet))) MarkNativeMismatch(view);
                    if (view.AppliedVersion != record.Version) _campaign.HandleStatePacket(packet, record.CapturedAt);
                    if (!(packet.IsAlive ? _campaign.EnsureClientReplica(packet.EntityId) : _campaign.EnsureTerminalClientReplica(packet))) return false;
                    var target = _campaign.GetTarget(packet.EntityId);
                    if (target != null) { view.Native = target; BindTarget(record.Id, target); }
                    bool applied = packet.IsAlive ? target != null && _campaign.ClientReplicaMatches(packet.EntityId)
                        : _campaign.TerminalClientReplicaMatches(packet);
                    if (applied) view.AppliedVersion = record.Version;
                    return applied;
                }
                return false;
            }
            catch (Exception ex)
            {
                if (view.LastAttempt - view.LastErrorAt >= 5)
                {
                    view.LastErrorAt = view.LastAttempt;
                    Log.Warning("WORLD", $"Apply {view.Record.Kind}/{view.Record.Id}: {ex.GetType().Name}: {ex.Message}");
                }
                return false;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int ReadNativeFrameCount() => Time.frameCount;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static float ReadNativeAuditTime() => Time.unscaledTime;

        private bool ApplyAircraft(View view)
        {
            var record = view.Record;
            var data = ReadCachedActor(record);
            if (data == null || data.Motion.PlayerId != record.Owner) return false;
            var player = _session.GetPlayer(record.Owner) ?? _session.AddPlayer(record.Owner, $"Peer_{record.Owner}");
            if (player.LifeId != record.Life)
            {
                if (record.Owner == _session.LocalPeerId) return false; // Wait for the scoped spawn grant.
                if (!_session.ApplyHostLife(record.Owner, record.Life)) return true; // Old life awaiting removal.
            }
            if (!data.Alive) return ApplyCanonicalAircraftLoss(_session, record, LocalAircraftLossConfirmed);
            if (!player.IsAlive && player.IsAwaitingRespawn) return DeferNativeApplication(view);
            bool loadoutChanged = player.LoadoutEpoch != data.LoadoutEpoch;
            player.LoadoutEpoch = data.LoadoutEpoch;
            var priorNative = view.Native;
            if (record.Owner == _session.LocalPeerId)
            {
                // A returning record may precede its life grant. Seed on the
                // active application path once that exact life is installed;
                // passive readiness checks must never change input sequences.
                _inputs?.ContinueSequences(Scope, record.Life, data);
                var local = _localAircraft();
                if (_restoringActors != null && _restoringActors.TryGetValue(record.Id, out var expected) && ReferenceEquals(local, expected))
                    return DeferNativeApplication(view);
                if (!HasRequiredAircraftStructure(record, data, local))
                {
                    MarkNativeMismatch(view);
                    if (_session.StateMachine.CurrentState == GameState.InGame && !_session.RestoreAircraftOnJoin)
                        RebuildLivingLocalAircraft?.Invoke(record, local);
                    return false;
                }
                view.Native = local; BindTarget(record.Id, local.Target);
            }
            else
            {
                var aircraft = _remotes.GetAircraft(record.Owner);
                if (!ReferenceEquals(view.Native, aircraft) || aircraft == null) MarkNativeMismatch(view);
                if (aircraft != null && (!_remotes.IsAircraftBindingCurrent(record.Owner, record.Life, aircraft)
                    || !HasRequiredAircraftStructure(record, data, aircraft)))
                {
                    MarkNativeMismatch(view); _remotes.RemovePeerForLife(record.Owner, record.Life);
                    view.Native = null; view.AppliedMotionVersion = 0; view.NativeLoadoutEpoch = 0;
                    return false;
                }
                if (aircraft == null) _remotes.RemovePeerForLife(record.Owner, record.Life);
                if (view.AppliedVersion != record.Version || aircraft == null)
                {
                    if (view.AppliedMotionVersion != record.Version || aircraft == null)
                    {
                        var motion = data.Motion;
                        motion.AircraftType = record.Archetype;
                        WithActiveAircraftSelection(player, record.Archetype, data.Loadout,
                            () => _remotes.HandleWorldStatePacket(record, motion));
                        aircraft = _remotes.GetAircraft(record.Owner);
                        if (aircraft != null) view.AppliedMotionVersion = record.Version;
                    }
                }
                if (aircraft == null) return false;
                if (!_remotes.IsAircraftBindingCurrent(record.Owner, record.Life, aircraft)
                    || !HasRequiredAircraftStructure(record, data, aircraft)) return false;
                view.Native = aircraft; BindTarget(record.Id, aircraft.Target);
            }
            if (!ReferenceEquals(priorNative, view.Native))
            {
                // Creating/restoring a replica is not another authorized refuel.
                loadoutChanged = false;
                view.NativeLoadoutEpoch = 0;
            }
            if (_damageBodies.TryGetValue(record.Id, out var body) && ReadNativeFrameCount() <= body.CreatedFrame) return false;
            if (!EnsureAircraftSystems(view, data, loadoutChanged)) return false;
            view.AppliedVersion = record.Version;
            return true;
        }

        private void TryFeedRemoteAircraftMotion(View view)
        {
            var record = view.Record;
            if (record == null || record.Kind != WorldObjectKind.Aircraft
                || record.Owner == _session.LocalPeerId
                || view.AppliedMotionVersion == record.Version
                || view.Native == null)
                return;
            var player = _session.GetPlayer(record.Owner);
            if (player == null || player.LifeId != record.Life || !player.IsAlive)
                return;
            var aircraft = _remotes?.GetAircraft(record.Owner);
            if (aircraft == null || !_remotes.IsAircraftBindingCurrent(record.Owner, record.Life, aircraft))
                return;
            var data = ReadCachedActor(record);
            if (data == null || !data.Alive || data.Motion.PlayerId != record.Owner)
                return;
            var motion = data.Motion;
            motion.AircraftType = record.Archetype;
            WithActiveAircraftSelection(player, record.Archetype, data.Loadout,
                () => _remotes.HandleWorldStatePacket(record, motion));
            view.AppliedMotionVersion = record.Version;
        }

        private bool RestoreHostAircraft(WorldRecord record)
        {
            var state = ReadCachedActor(record);
            if (record.Owner == _session.LocalPeerId)
            {
                var own = _localAircraft();
                bool broken = !HasRequiredAircraftStructure(record, state, own);
                if (broken)
                { RebuildLivingLocalAircraft?.Invoke(record, own); return false; }
                if (_restoringActors != null && _restoringActors.ContainsKey(record.Id))
                {
                    if (!_views.TryGetValue(record.Id, out var restoring)) return false;
                    restoring.Record = record;
                    ApplyAndVerify(restoring, ReadNativeAuditTime());
                    if (_damageBodies.TryGetValue(record.Id, out var saved) && saved.RecordId != 0
                        && _views.TryGetValue(saved.RecordId, out var damageView)) ApplyAndVerify(damageView, ReadNativeAuditTime());
                    return false; // Only strict owner completion releases capture.
                }
                return true;
            }
            var aircraft = _remotes.GetAircraft(record.Owner);
            if (aircraft != null && !HasRequiredAircraftStructure(record, state, aircraft))
            { _remotes.RemovePeerForLife(record.Owner, record.Life); aircraft = null; }
            if (aircraft == null)
            {
                var savedMotion = state.Motion;
                _remotes.RemovePeerForLife(record.Owner, record.Life);
                savedMotion.AircraftType = record.Archetype;
                WithActiveAircraftSelection(_session.GetPlayer(record.Owner), record.Archetype, state.Loadout,
                    () => _remotes.HandleWorldStatePacket(record, savedMotion));
                aircraft = _remotes.GetAircraft(record.Owner);
                if (aircraft == null) return false;
            }
            if (!HasRequiredAircraftStructure(record, state, aircraft)) return false;
            BindTarget(record.Id, aircraft.Target);
            if (!_damageBodies.TryGetValue(record.Id, out var body) || !body.RestorePending) return true;
            if (ReadNativeFrameCount() <= body.CreatedFrame) return false;
            if (!EnsureAircraftSystems(new View { Record = record, Native = aircraft }, state, false)) return false;
            if (body.RecordId != 0 && World.Objects.TryGetValue(body.RecordId, out var damage)
                && !ApplyDamageState(new View { Record = damage })) return false;
            body.RestorePending = false;
            return true;
        }

        private void BindTarget(ulong id, Target target)
        {
            if (target == null) return;
            _targets[id] = target; _targetIds[target] = id;
            if (World.Objects.TryGetValue(id, out var actor))
                _actorOwners[id] = actor.Kind == WorldObjectKind.Aircraft ? actor.Owner : 0;
            BindDamage(id, target);
            var controller = target.GetComponentInParent<RemoteAircraftController>();
            if (controller != null) controller.WorldCountermeasures = true;
        }

        internal ulong ResolveTargetId(Target target) => !ReferenceEquals(target, null) && _targetIds.TryGetValue(target, out ulong id) ? id : 0;
        internal Target ResolveTarget(ulong id) => _targets.TryGetValue(id, out var target) && target != null ? target : null;

        private void OnRemoved(ulong id)
        {
            _poseAcceptedAt?.Remove(id);
            _poseHistory?.Remove(id);
            _restoringActors?.Remove(id);
            ForgetDamage(id);
            // Keep the target-to-ID entry until match reset so an in-flight weapon can
            // still attribute a hit after its source aircraft has been destroyed.
            _targets.Remove(id);
            if (!_views.TryGetValue(id, out var view)) return;
            _views.Remove(id);
            _viewSchedule.Remove(id);
            if (view.Record.Kind == WorldObjectKind.MapChange) RemoveMapView(view);
            if (view.Record.Kind == WorldObjectKind.Bullet) RetireBulletView(view);
            if (view.Record.Kind == WorldObjectKind.Munition || view.Record.Kind == WorldObjectKind.Bomblet) RetireMunitionView(view);
            if (view.Record.Kind == WorldObjectKind.Countermeasure) RetireCountermeasureView(view);
            if (view.Record.Kind == WorldObjectKind.Aircraft)
            {
                // A removal or complete-inventory retirement can arrive before the
                // terminal actor/damage snapshot. Use the same scoped loss route;
                // reset/teardown and retired older lives cannot end a current flight.
                if (Active && view.Record.Scope.Equals(Scope) && IsFlightPhase(_session.StateMachine.CurrentState))
                    ApplyCanonicalAircraftLoss(_session, view.Record, LocalAircraftLossConfirmed, retired: true);
                if (view.Record.Owner != _session.LocalPeerId)
                    _remotes.RemovePeerForLife(view.Record.Owner, view.Record.Life);
            }
            else if (view.Record.Kind == WorldObjectKind.Vehicle || view.Record.Kind == WorldObjectKind.CampaignAircraft)
                _campaign.RemoveClientReplica(PacketSerializer.DeserializeCampaignEntityState(view.Record.Payload).EntityId);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_scores != null) _scores.OnScoresChanged -= CaptureScoreState;
            DisposeCombat();
            DisposeAmmoBelts();
            _campaign.PublishWorldState = null;
            _campaign.CollectInterestAnchors = null;
            _campaignRuntime.PublishWorldSnapshot = null;
            Reset(default);
            _states.World.Changed -= OnRecord; _states.World.Removed -= OnRemoved;
            _inputs.Command -= OnCommand; _inputs.PoseCommand -= AcceptAircraftPose; _inputs.CoverageChanged -= PublishAircraftInputCoverage; _inputs.Accepted -= OnWorldInputAccepted;
            _states.Dispose(); _inputs.Dispose(); Fault = null;
            RadarState = null; LocalAircraftLossConfirmed = null;
            LocalRepairPending = null; RebuildLivingLocalAircraft = null; RebuildLivingCampaignBody = null;
            LocalLoadoutEditing = null;
        }
    }
}
