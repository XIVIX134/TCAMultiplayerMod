using System;
using System.Collections.Generic;
using System.Linq;
using Falcon;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.Vehicles;
using HarmonyLib;
using TCAMultiplayer.Patches;
using TCAMultiplayer.Protocol;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private sealed class MunitionBody
        {
            internal Component Native;
            internal GameObject Root;
            internal WorldMotionState State;
            internal ulong Id;
            internal uint Life;
            internal int Station;
            internal double BornAt;
            internal bool Child, Ended;
            internal StoreData Data;
        }
        private readonly Dictionary<ulong, MunitionBody> _munitions = new Dictionary<ulong, MunitionBody>();
        private readonly Dictionary<Component, MunitionBody> _munitionBodies = new Dictionary<Component, MunitionBody>();
        private readonly Dictionary<uint, MunitionBody> _predictedMunitions = new Dictionary<uint, MunitionBody>();
        private readonly List<MunitionBody> _munitionScratch = new List<MunitionBody>(16);
        private readonly List<uint> _predictedMunitionScratch = new List<uint>(8);
        private uint _releasingSequence;
        private int _releasingStation;
        private WorldInput _releaseInput;
        private bool _materializingMunition;
        internal bool IsMaterializingReplica => _materializingMunition;
        private static Action<Store> _captureMunitionAllocation;
        private static readonly AccessTools.FieldRef<Munition, PhysicMaterial> MunitionImpactMaterial = AccessTools.FieldRefAccess<Munition, PhysicMaterial>("impactMaterial");
        private static readonly AccessTools.FieldRef<Bomblet, PhysicMaterial> BombletImpactMaterial = AccessTools.FieldRefAccess<Bomblet, PhysicMaterial>("impactMaterial");
        private static readonly AccessTools.FieldRef<Bomblet, StoreData> BombletData = AccessTools.FieldRefAccess<Bomblet, StoreData>("storeData");

        [HarmonyPatch(typeof(Store), "InitializeStore")]
        private static class NativeMunitionAllocationCapture
        {
            [HarmonyPrefix]
            private static void Before(Store __instance) => _captureMunitionAllocation?.Invoke(__instance);
        }

        private void InitializeMunitions()
        {
            WorldCombatPatch.ReleaseWeapon = RequestRelease;
            WorldCombatPatch.ReleaseFinished = () => _releasingSequence = 0;
            WorldCombatPatch.MunitionCreated = CaptureMunition;
            WorldCombatPatch.MunitionEnded = CaptureMunitionEnd;
            WorldCombatPatch.BombletCreated = CaptureBomblet;
            WorldCombatPatch.BombletEnded = CaptureBombletEnd;
        }

        private void ResetMunitions()
        {
            foreach (var body in _munitionBodies.Values.ToArray())
            {
                var root = body.Root != null ? body.Root : body.Native != null ? body.Native.gameObject : null;
                if (root != null) DestroyTransientAllocation(root);
            }
            _munitions.Clear(); _munitionBodies.Clear(); _predictedMunitions.Clear(); _pendingRearm = 0;
        }

        private void DisposeMunitions()
        {
            WorldCombatPatch.ReleaseWeapon = null; WorldCombatPatch.ReleaseFinished = null;
            WorldCombatPatch.MunitionCreated = null; WorldCombatPatch.MunitionEnded = null;
            WorldCombatPatch.BombletCreated = null; WorldCombatPatch.BombletEnded = null;
        }

        private bool RequestRelease(FireControl control)
        {
            if (Active && IsLocalNativeInputBlocked(control?.OwnShip?.Target)) return false;
            if (!Active || _session.IsHost) return true;
            if (control.OwnShip != _localAircraft() || !_inputs.HasClock || RearmPending) return false;
            if (control.IsNavMode || control.OwnShip.ArePilotsEjected || control.OwnShip.LandingGear.IsWeightOnWheels) return false;
            var launcher = control.GetSelectedLauncher();
            var munition = launcher?.PeekNextWeapon();
            if (munition == null) return false;
            var p = ReadMunitionPose(munition);
            // Native releases inherit the velocity at the station, including
            // the aircraft's rotation. Center velocity loses that component.
            var inherited = control.OwnShip.Rigidbody.GetPointVelocity(munition.transform.position);
            p.Vx = inherited.x; p.Vy = inherited.y; p.Vz = inherited.z;
            // Native UniAircraft.FixedUpdate copies Radar.LockedTarget onto the active weapon;
            // fall back to Radar.LockedTarget if the player switches weapons and fires before
            // the next physics step updates munition.Target.
            p.Target = ResolveTargetId(munition.Target ?? (control.OwnShip.Radar?.IsLocked == true ? control.OwnShip.Radar.LockedTarget : null));
            _releasingStation = launcher.StationNumber;
            _releasingSequence = _inputs.Submit(WorldInputKind.MunitionRelease,
                new WorldReleaseRequest { Station = _releasingStation, Type = munition.Data.Name, Motion = p }.Serialize());
            return _releasingSequence != 0;
        }

        private void AcceptRelease(ulong peer, WorldInput input)
        {
            var request = WorldReleaseRequest.Deserialize(input.Payload);
            var aircraft = GetPlayerAircraft(peer);
            if (request == null || aircraft?.Stores?.StationToLaunchers == null
                || !aircraft.Stores.StationToLaunchers.TryGetValue(request.Station, out var launcher))
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            var loaded = launcher.PeekNextWeapon();
            if (loaded == null) { _inputs.Reject(peer, input, WorldInputRejection.NoAmmo); return; }
            var p = request.Motion;
            var position = _origin.AbsoluteToLocal(p.X, p.Y, p.Z);
            var rotation = new Quaternion(p.Qx, p.Qy, p.Qz, p.Qw);
            var inheritedVelocity = new Vector3(p.Vx, p.Vy, p.Vz);
            double lagSeconds = Math.Max(0, _inputs.HostTime - input.HostTime);
            float tolerance = 25 + aircraft.Target.Velocity.magnitude * (float)(.2 + lagSeconds);
            float allowedAngle = Math.Min(45f, 20f + 120f * (float)lagSeconds);
            if (loaded.Data.Name != request.Type || (position - loaded.transform.position).sqrMagnitude > tolerance * tolerance
                || Quaternion.Angle(loaded.transform.rotation, rotation) > allowedAngle
                || (inheritedVelocity - aircraft.Target.Velocity).sqrMagnitude > 10000)
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            _releaseInput = input;
            try
            {
                var munition = launcher.ReleaseNextWeapon();
                munition.transform.SetPositionAndRotation(position, rotation);
                munition.Target = ResolveTarget(p.Target);
                munition.Launch(inheritedVelocity);
                aircraft.Stores.RemoveStoreFromStation(munition);
                // Remote requests use the native launcher directly, so the
                // FireControl release loop cannot prune its exhausted station.
                RepairWeaponGroups(aircraft);
            }
            catch (Exception ex)
            {
                Core.Log.Warning("WORLD-COMBAT", "Release failed: " + ex.Message);
                _inputs.Reject(peer, input, WorldInputRejection.NativeFailure);
            }
            finally { _releaseInput = null; }
        }

        private WorldMotionState ReadMunitionPose(Munition munition)
        {
            Vector3 position = munition.IsLaunched ? munition.GetUnityPosition() : munition.transform.position;
            Vector3 velocity = munition.IsLaunched ? munition.GetVelocity() : Vector3.zero;
            Quaternion rotation = munition.IsLaunched ? munition.GetRotation() : munition.transform.rotation;
            var p = new WorldMotionState { Vx = velocity.x, Vy = velocity.y, Vz = velocity.z,
                Qx = rotation.x, Qy = rotation.y, Qz = rotation.z, Qw = rotation.w,
                Age = munition.SecondsSinceLaunch, Lifetime = Mathf.Clamp(munition.SecondsSinceLaunch + munition.GetTimeBeforeSelfDestruct(), 1, 3600),
                Source = ResolveTargetId(munition.Ownship),
                Target = ResolveTargetId(munition.HasSeeker ? munition.Seeker.Target : munition.Target),
                // Native ThreatWarning.IsMissileAThreat checks (Seeker.IsTracking && !Seeker.IsSpoofed).
                // While chasing a flare decoy, native Seeker keeps IsTracking=true with IsSpoofed=true,
                // and Seeker.AssignTarget(null) leaves IsTracking=true when SARH lock breaks.
                // Require non-null munition/seeker targets and !IsSpoofed so the victim's RWR clears immediately.
                Tracking = munition.HasSeeker && munition.Seeker.IsTracking && !munition.Seeker.IsSpoofed
                    && munition.Target != null && munition.Seeker.Target != null };
            _origin.LocalToAbsolute(position, out p.X, out p.Y, out p.Z);
            return p;
        }

        private void CaptureMunition(Munition native)
        {
            if (!Active || _materializingMunition || _munitionBodies.ContainsKey(native)) return;
            var p = ReadMunitionPose(native);
            World.Objects.TryGetValue(p.Source, out var actor);
            var body = new MunitionBody { Native = native, Root = native.gameObject, State = p, BornAt = _inputs.HostTime,
                Data = native.Data, Life = actor?.Life ?? 0, Station = _releasingStation };
            _munitionBodies[native] = body;
            if (_session.IsHost)
            {
                p.Request = _releaseInput?.Sequence ?? 0; p.Epoch = _releaseInput?.LoadoutEpoch ?? 0;
                body.Id = World.Create(WorldObjectKind.Munition, actor?.Owner ?? 0, actor?.Life ?? 0, native.Data.Name, p.Serialize()).Id;
                _munitions[body.Id] = body;
            }
            else
            {
                p.Request = _releasingSequence; p.Epoch = _session.GetLocalPlayer()?.LoadoutEpoch ?? 0;
                if (_releasingSequence != 0) _predictedMunitions[_releasingSequence] = body;
                AttachMunitionPresentation(native, p);
            }
        }

        private RemoteCampaignMissile AttachMunitionPresentation(Munition native, WorldMotionState p, double sourceHostTime = 0.0)
        {
            var presentation = native.GetComponent<RemoteCampaignMissile>() ?? native.gameObject.AddComponent<RemoteCampaignMissile>();
            presentation.Initialize(native, new MissileLaunchPacket { OwnerTargetId = p.Source, TargetId = p.Target, IsTracking = p.Tracking,
                LaunchPosX = p.X, LaunchPosY = p.Y, LaunchPosZ = p.Z, LaunchVelX = p.Vx, LaunchVelY = p.Vy, LaunchVelZ = p.Vz,
                HasFlightState = true, SecondsSinceLaunch = p.Age }, _origin, ResolveTransientNativeTarget,
                () => _inputs.HasClock ? _inputs.HostTime : 0.0, sourceHostTime);
            return presentation;
        }

        private void CaptureBomblet(Bomblet native, StoreData data)
        {
            if (!Active || !_session.IsHost || _materializingMunition) return;
            var p = new WorldMotionState { Source = ResolveTargetId(native.OwnShip), Lifetime = 120 };
            World.Objects.TryGetValue(p.Source, out var actor);
            var body = new MunitionBody { Native = native, Root = native.gameObject, State = p, BornAt = _inputs.HostTime, Child = true, Data = data };
            CaptureChildMotion(body);
            // Children allocate world IDs; they never consume the parent's request sequence.
            body.Id = World.Create(WorldObjectKind.Bomblet, actor?.Owner ?? 0, actor?.Life ?? 0, data.Name, p.Serialize()).Id;
            _munitions[body.Id] = body; _munitionBodies[native] = body;
        }

        private void CaptureChildMotion(MunitionBody body)
        {
            var native = (Bomblet)body.Native;
            var p = body.State;
            _origin.LocalToAbsolute(native.transform.position, out p.X, out p.Y, out p.Z);
            p.Vx = native.Velocity.x; p.Vy = native.Velocity.y; p.Vz = native.Velocity.z;
            var q = native.transform.rotation; p.Qx = q.x; p.Qy = q.y; p.Qz = q.z; p.Qw = q.w;
            p.Age = (float)(_inputs.HostTime - body.BornAt);
        }

        private void CaptureMunitionEnd(Munition native, Vector3 position, bool air)
        {
            if (!Active || !_session.IsHost || !_munitionBodies.TryGetValue(native, out var body) || body.Ended) return;
            var material = MunitionImpactMaterial(native);
            string effect = air ? native.Data.Effects.Air
                : Falcon.World.MaterialLibrary.Library.IsWater(material) ? native.Data.Effects.Water : native.Data.Effects.Ground;
            EndMunition(body, position, effect);
        }

        private void CaptureBombletEnd(Bomblet native, Vector3 position)
        {
            if (!Active || !_session.IsHost || !_munitionBodies.TryGetValue(native, out var body) || body.Ended) return;
            string effect = Falcon.World.MaterialLibrary.Library.IsWater(BombletImpactMaterial(native)) ? body.Data.Effects.Water : body.Data.Effects.Ground;
            EndMunition(body, position, effect);
        }

        private void EndMunition(MunitionBody body, Vector3 position, string effect)
        {
            if (body.Ended || !World.Objects.ContainsKey(body.Id)) return;
            body.Ended = true;
            var p = body.State; p.Terminal = 1; p.Effect = effect ?? ""; p.Event++;
            _origin.LocalToAbsolute(position, out p.X, out p.Y, out p.Z);
            _states.SendRecordReliably(World.Update(body.Id, p.Serialize()));
            _retireAt[body.Id] = _inputs.HostTime + 2;
        }

        private void UpdateMunitions()
        {
            if (_session.IsHost)
            {
                if (_munitions.Count == 0) return;
                _munitionScratch.Clear();
                foreach (var body in _munitions.Values) _munitionScratch.Add(body);
                for (int i = 0; i < _munitionScratch.Count; i++)
                {
                    var body = _munitionScratch[i];
                    if (body.Native == null)
                    {
                        if (!body.Ended) EndMunition(body, _origin.AbsoluteToLocal(body.State.X, body.State.Y, body.State.Z), "");
                        _munitions.Remove(body.Id);
                        if (!ReferenceEquals(body.Native, null)) _munitionBodies.Remove(body.Native);
                        continue;
                    }
                    if (body.Ended) continue;
                    if (body.Child) CaptureChildMotion(body);
                    else
                    {
                        var native = (Munition)body.Native;
                        UpdateSupportedGuidance(native, body.State.Source);
                        var captured = ReadMunitionPose(native);
                        captured.Request = body.State.Request; captured.Epoch = body.State.Epoch;
                        captured.Source = body.State.Source;
                        body.State = captured;
                    }
                    World.Update(body.Id, body.State.Serialize());
                }
                _munitionScratch.Clear();
            }
            else if (_predictedMunitions.Count > 0)
            {
                _predictedMunitionScratch.Clear();
                var localPlayer = _session.GetLocalPlayer();
                uint localLife = localPlayer?.LifeId ?? 0;
                uint localEpoch = localPlayer?.LoadoutEpoch ?? 0;
                double hostTime = _inputs.HostTime;
                foreach (var pair in _predictedMunitions)
                    if (hostTime - pair.Value.BornAt > 2 || pair.Value.Life != localLife
                        || pair.Value.State.Epoch != localEpoch)
                        _predictedMunitionScratch.Add(pair.Key);
                for (int i = 0; i < _predictedMunitionScratch.Count; i++)
                    RejectPredictedMunition(_predictedMunitionScratch[i]);
                _predictedMunitionScratch.Clear();
            }
        }

        private bool ApplyMunition(View view)
        {
            var record = view.Record;
            var p = WorldMotionState.Deserialize(record.Payload);
            if (p == null) return false;
            if (!_inputs.HasClock)
            {
                if (p.Terminal != 0 && !RetireMunitionView(view)) return false;
                return DeferNativeApplication(view);
            }
            bool hadBody = view.Native != null && view.AppliedVersion != 0;
            if (record.Owner == _session.LocalPeerId && p.Request != 0
                && _predictedMunitions.TryGetValue(p.Request, out var prediction)
                && prediction.Life == record.Life && prediction.State.Epoch == p.Epoch)
            {
                if (view.Native == null) { view.Native = prediction.Native; prediction.Id = record.Id; _munitions[record.Id] = prediction; }
                else if (!ReferenceEquals(view.Native, prediction.Native)) RejectPredictedMunition(p.Request);
                _predictedMunitions.Remove(p.Request);
            }
            float elapsed = (float)Math.Max(0, _inputs.HostTime - record.CapturedAt);
            if (p.Terminal != 0 || p.Age + elapsed >= p.Lifetime)
            {
                if (!RetireMunitionView(view)) return false;
                return ApplyTransientEffect(view, p, hadBody && p.Terminal != 0, false);
            }
            bool sourceReady = ResolveTransientTarget(p.Source, out var source);
            bool targetReady = ResolveTransientTarget(p.Target, out _);
            var data = GameDataStores.GetByName(record.Archetype);
            if (data == null) return false;
            if (view.Native == null && _munitions.TryGetValue(record.Id, out var tracked))
            {
                MarkNativeMismatch(view);
                if (tracked.Native != null) view.Native = tracked.Native;
                else if (!RetireMunitionView(view)) return false;
            }
            if (!ReferenceEquals(view.Native, null) && (view.Native == null || !_munitionBodies.TryGetValue(view.Native, out var owned)
                || owned.Id != record.Id || (record.Kind == WorldObjectKind.Bomblet
                    ? !(view.Native is Bomblet) : !(view.Native is Munition))))
            { MarkNativeMismatch(view); if (!RetireMunitionView(view)) return false; }
            var position = _origin.AbsoluteToLocal(p.X, p.Y, p.Z);
            var velocity = new Vector3(p.Vx, p.Vy, p.Vz);
            var rotation = new Quaternion(p.Qx, p.Qy, p.Qz, p.Qw);
            if (record.Kind == WorldObjectKind.Bomblet)
            {
                var child = view.Native as Bomblet;
                if (child != null && (!child.IsLaunched || !ReferenceEquals(BombletData(child), data)))
                { MarkNativeMismatch(view); if (!RetireMunitionView(view)) return false; child = null; }
                if (child == null)
                {
                    hadBody = false;
                    MarkNativeMismatch(view);
                    var prefab = Resources.Load<GameObject>("Stores/_Bomblet");
                    if (prefab == null) return DeferNativeApplication(view);
                    GameObject allocation = null;
                    try
                    {
                        allocation = Object.Instantiate(prefab);
                        child = allocation.GetComponent<Bomblet>();
                        if (child == null) return false;
                        _materializingMunition = true;
                        child.Launch(data, source, position + Falcon.World.FloatingOrigin.TotalOffset, velocity);
                        child.enabled = false;
                        if (!child.IsLaunched || !ReferenceEquals(BombletData(child), data)) return false;
                        TrackMunitionView(view, child, p, data);
                        allocation = null;
                    }
                    finally
                    {
                        _materializingMunition = false;
                        if (allocation != null) DestroyTransientAllocation(allocation);
                    }
                }
                bool matches = child.gameObject.activeInHierarchy && !child.enabled && child.OwnShip == source
                    && FiniteTransient(child.Position) && FiniteTransient(child.Velocity);
                if (!matches) MarkNativeMismatch(view);
                if (!matches || view.AppliedVersion != record.Version)
                {
                    child.enabled = false; child.gameObject.SetActive(true); child.OwnShip = source;
                    child.Position = position + Falcon.World.FloatingOrigin.TotalOffset; child.Velocity = velocity;
                    child.transform.SetPositionAndRotation(position, rotation);
                }
                if (!child.gameObject.activeInHierarchy || child.enabled || !child.IsLaunched
                    || !ReferenceEquals(BombletData(child), data) || child.OwnShip != source
                    || !FiniteTransient(child.Position) || !FiniteTransient(child.Velocity)) return false;
            }
            else
            {
                var native = view.Native as Munition;
                if (native != null && (!native.IsLaunched || native.HasExploded || !ReferenceEquals(native.Data, data)
                    || !FiniteTransient(native.SecondsSinceLaunch) || native.SecondsSinceLaunch < 0))
                { MarkNativeMismatch(view); if (!RetireMunitionView(view)) return false; native = null; }
                if (native == null)
                {
                    hadBody = false;
                    MarkNativeMismatch(view);
                    if (Resources.Load<Store>("Stores/_Munition") == null) return DeferNativeApplication(view);
                    Store allocation = null;
                    var previousCapture = _captureMunitionAllocation;
                    try
                    {
                        // SpawnStore initializes after allocation. Capture its
                        // handle before initialization can throw inside the factory.
                        _captureMunitionAllocation = allocated => { if (ReferenceEquals(allocation, null)) allocation = allocated; };
                        allocation = GameDataStores.SpawnStore(record.Archetype);
                        native = allocation != null ? allocation.GetComponent<Munition>() : null;
                        if (native == null || !ReferenceEquals(native.Data, data)) return false;
                        native.transform.SetPositionAndRotation(position, rotation);
                        _materializingMunition = true;
                        native.Launch(velocity);
                        var controller = AttachMunitionPresentation(native, p, record.CapturedAt);
                        if (!controller.Ensure(native, p, _origin, ResolveTransientNativeTarget, record.CapturedAt)) return false;
                        TrackMunitionView(view, native, p, data);
                        allocation = null;
                    }
                    finally
                    {
                        _captureMunitionAllocation = previousCapture;
                        _materializingMunition = false;
                        if (allocation != null) DestroyTransientAllocation(allocation.gameObject);
                    }
                }
                var presentation = native.GetComponent<RemoteCampaignMissile>();
                if (presentation == null || !presentation.Matches(native, p, _origin))
                {
                    MarkNativeMismatch(view);
                    if (presentation == null) presentation = AttachMunitionPresentation(native, p, record.CapturedAt);
                    if (!presentation.Ensure(native, p, _origin, ResolveTransientNativeTarget, record.CapturedAt)) return false;
                }
            }
            if (!sourceReady || !targetReady) return DeferNativeApplication(view);
            if (!ApplyTransientEffect(view, p, hadBody, false)) return false;
            view.AppliedVersion = record.Version; return true;
        }

        private void TrackMunitionView(View view, Component native, WorldMotionState state, StoreData data)
        {
            view.Native = native;
            _munitions[view.Record.Id] = _munitionBodies[native] = new MunitionBody { Id = view.Record.Id, Native = native, Root = native.gameObject,
                State = state, Data = data, Life = view.Record.Life, Child = native is Bomblet };
        }

        private bool RetireMunitionView(View view)
        {
            if (_munitions.TryGetValue(view.Record.Id, out var body))
            {
                var native = body.Native;
                var root = body.Root != null ? body.Root : native != null ? native.gameObject : null;
                if (root != null)
                {
                    DestroyTransientAllocation(root);
                    if (root != null && root.activeInHierarchy) return false;
                }
                if (!ReferenceEquals(native, null)) _munitionBodies.Remove(native);
                _munitions.Remove(view.Record.Id);
            }
            view.Native = null; return true;
        }

        private static void DestroyTransientAllocation(GameObject allocation)
        {
            // Destroy is delayed by Unity; remove collision/update participation now.
            try { allocation.SetActive(false); }
            finally { Object.Destroy(allocation); }
        }

        private bool ResolveTransientTarget(ulong id, out Target target)
        {
            target = null;
            if (id == 0 || World.IsRetired(id)) return true;
            target = ResolveTarget(id);
            if (target != null) return true;
            // A retired/dead source does not redirect a projectile to its owner's
            // replacement life. An unresolved live identity remains a dependency.
            if (!World.Objects.TryGetValue(id, out var actor)) return false;
            if (actor.Kind == WorldObjectKind.Aircraft) return WorldActorState.Deserialize(actor.Payload)?.Alive == false;
            return (actor.Kind == WorldObjectKind.CampaignAircraft || actor.Kind == WorldObjectKind.Vehicle)
                && !PacketSerializer.DeserializeCampaignEntityState(actor.Payload).IsAlive;
        }

        private Target ResolveTransientNativeTarget(ulong id)
        { ResolveTransientTarget(id, out var target); return target; }

        private static bool FiniteTransient(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool FiniteTransient(Vector3 value) => FiniteTransient(value.x) && FiniteTransient(value.y) && FiniteTransient(value.z);

        private bool ApplyTransientEffect(View view, WorldMotionState state, bool observedLiveBody, bool bullet)
        {
            if (state.Event <= view.LastEffect) return true;
            double now = _inputs.HostTime;
            // An event captured during flight is stale once its body would have
            // expired. A bullet's timed-fuze event is captured at expiry itself.
            if (state.Terminal == 0 && (!bullet || state.Age < state.Lifetime)
                && state.Age + Math.Max(0, now - view.Record.CapturedAt) >= state.Lifetime)
            { view.LastEffect = state.Event; view.PendingEffect = 0; return true; }
            if (view.PendingEffect != state.Event)
            {
                // Late entry and catch-up must never replay historical effects.
                // On bullets, UpdateBullets clears stale (>0.25 s) ricochet effects
                // before sending Terminal=1 so coalesced terminal bursts still play.
                bool recent = observedLiveBody && now - view.Record.CapturedAt <= .5
                    && _session.StateMachine.CurrentState != Core.GameState.CatchingUp
                    && !string.IsNullOrEmpty(state.Effect);
                if (!recent)
                { view.LastEffect = state.Event; view.PendingEffect = 0; return true; }
                view.PendingEffect = state.Event;
                view.EffectRetryUntil = view.Record.CapturedAt + .5;
            }
            if (now >= view.EffectRetryUntil)
            { view.LastEffect = state.Event; view.PendingEffect = 0; return true; }
            bool played = false;
            try
            {
                var position = _origin.AbsoluteToLocal(state.X, state.Y, state.Z);
                if (bullet) played = TryPlayBulletEffect(state, position);
                else
                {
                    var prefab = GameData.GetResource(state.Effect);
                    if (prefab != null)
                    {
                        var effect = Object.Instantiate(prefab, position, Quaternion.identity);
                        played = effect != null && effect.activeInHierarchy;
                        if (effect != null && !played) DestroyTransientAllocation(effect);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_bulletEffectFailureReported)
                {
                    _bulletEffectFailureReported = true;
                    try { Core.Log.Warning("WORLD-COMBAT", "Transient effect unavailable: " + ex.GetType().Name + ": " + ex.Message); }
                    catch (Exception) { /* Diagnostics cannot block terminal cleanup. */ }
                }
            }
            if (!played) return DeferNativeApplication(view);
            view.LastEffect = state.Event; view.PendingEffect = 0; return true;
        }

        private void RejectPredictedMunition(uint sequence)
        {
            if (!_predictedMunitions.TryGetValue(sequence, out var body)) return;
            var root = body.Root != null ? body.Root : body.Native != null ? body.Native.gameObject : null;
            if (root != null) DestroyTransientAllocation(root);
            if (!ReferenceEquals(body.Native, null)) _munitionBodies.Remove(body.Native);
            _predictedMunitions.Remove(sequence);
        }

        private void UpdateSupportedGuidance(Munition munition, ulong source)
        {
            if (!munition.HasSeeker || !World.Objects.TryGetValue(source, out var actor)
                || actor.Kind != WorldObjectKind.Aircraft || actor.Owner == _session.LocalPeerId) return;
            var radar = GetPlayerAircraft(actor.Owner)?.Radar;
            if (radar == null) return;
            var target = radar.LockedTarget;
            switch (munition.SeekerSignature)
            {
                case GuidanceType.Command: munition.SetTarget(target); break;
                case GuidanceType.SemiActiveRadar:
                    munition.SetTarget(target != null && radar.IsDetectable(target, radar.Transform.position, radar.Transform.forward, true) ? target : null);
                    break;
                case GuidanceType.Laser:
                    munition.SetTarget(target != null && Falcon.Utilities.TerrainTools.HasLineOfSight(radar.Transform.position, target.Position, radar.Data.MaxRange) ? target : null);
                    break;
            }
        }
    }
}
