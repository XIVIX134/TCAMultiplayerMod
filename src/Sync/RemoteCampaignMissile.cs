using System;
using System.Collections.Generic;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.World;
using HarmonyLib;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    // Campaign guidance, random error, collisions and fuzes run only on the host.
    // Clients retain the native munition, motor effects and threat-warning registration.
    public sealed class RemoteCampaignMissile : MonoBehaviour
    {
        private static readonly AccessTools.FieldRef<Munition, Vector3> NativePosition = AccessTools.FieldRefAccess<Munition, Vector3>("position");
        private static readonly AccessTools.FieldRef<Munition, Vector3> NativeVelocity = AccessTools.FieldRefAccess<Munition, Vector3>("velocity");
        private static readonly AccessTools.FieldRef<Munition, Quaternion> NativeRotation = AccessTools.FieldRefAccess<Munition, Quaternion>("rotation");
        private static readonly AccessTools.FieldRef<Munition, float> NativeAge = AccessTools.FieldRefAccess<Munition, float>("<SecondsSinceLaunch>k__BackingField");
        private static readonly AccessTools.FieldRef<Seeker, bool> Tracking = AccessTools.FieldRefAccess<Seeker, bool>("<IsTracking>k__BackingField");
        private static readonly AccessTools.FieldRef<Munition, List<Motor>> Motors = AccessTools.FieldRefAccess<Munition, List<Motor>>("Motors");
        private readonly InterpolationBuffer _buffer = new InterpolationBuffer(32, 0.1f);
        private Munition _munition;
        private FloatingOriginService _origin;
        private Func<ulong, Target> _resolveTarget;
        private Func<double> _hostClock;
        private ulong _ownerId, _targetId;
        private bool _tracking;
        private float _latestAge = -1f, _motorAge;
        private MissilePositionSyncPacket _acceptedFlight;
        private bool _hasAppliedFlight;

        public void SetHostClock(Func<double> hostClock)
        {
            _hostClock = hostClock;
            _buffer.ConfigureAdaptiveDelay(minDelay: 0.045f, maxDelay: 0.22f, enabled: hostClock != null);
            _buffer.ConfigureLatencyCompensation(enabled: hostClock != null, maxLeadSeconds: 0.28f);
        }

        public void Initialize(Munition munition, MissileLaunchPacket packet, FloatingOriginService origin, Func<ulong, Target> resolveTarget, Func<double> hostClock = null, double sourceHostTime = 0.0)
        {
            // An existing native motor has already advanced with this age. A
            // replacement controller must not replay its entire launch history.
            _motorAge = munition.SecondsSinceLaunch;
            _latestAge = -1;
            _hasAppliedFlight = false;
            _buffer.Clear();
            _munition = munition;
            _origin = origin;
            _resolveTarget = resolveTarget;
            if (hostClock != null) SetHostClock(hostClock);
            _ownerId = packet.OwnerTargetId;
            munition.enabled = false;
            foreach (var collider in munition.GetComponentsInChildren<Collider>(true))
                collider.enabled = false;
            enabled = true;
            SetTracking(packet.TargetId, packet.IsTracking);
            var rotation = munition.transform.rotation;
            AddSnapshot(new MissilePositionSyncPacket
            {
                HasFlightState = true, SecondsSinceLaunch = packet.SecondsSinceLaunch,
                PosX = packet.LaunchPosX, PosY = packet.LaunchPosY, PosZ = packet.LaunchPosZ,
                VelX = packet.LaunchVelX, VelY = packet.LaunchVelY, VelZ = packet.LaunchVelZ,
                RotX = rotation.x, RotY = rotation.y, RotZ = rotation.z, RotW = rotation.w
            }, sourceHostTime);
        }

        public void SetTracking(ulong targetId, bool tracking)
        {
            _targetId = targetId;
            _tracking = tracking;
            RefreshTargets();
        }

        private void RefreshTargets()
        {
            _munition.Ownship = _resolveTarget(_ownerId);
            _munition.SetTarget(_resolveTarget(_targetId));
            if (_munition.HasSeeker)
                Tracking(_munition.Seeker) = _tracking && _munition.Target != null;
        }

        public void AddSnapshot(MissilePositionSyncPacket packet, double sourceHostTime = 0.0)
        {
            if (!packet.HasFlightState || !IsValidFlightState(packet) || packet.SecondsSinceLaunch <= _latestAge)
                return;
            _latestAge = packet.SecondsSinceLaunch;
            _acceptedFlight = packet;
            _buffer.AddSample(new InterpolationSample
            {
                PosX = packet.PosX, PosY = packet.PosY, PosZ = packet.PosZ,
                VelX = packet.VelX, VelY = packet.VelY, VelZ = packet.VelZ,
                RotX = packet.RotX, RotY = packet.RotY, RotZ = packet.RotZ, RotW = packet.RotW,
                RemoteTimestamp = packet.SecondsSinceLaunch, LocalReceiveTime = Time.fixedTime,
                SourceHostTime = sourceHostTime
            });
        }

        // Compare the controller's accepted flight state, not a moving render
        // transform against the newest host position. Valid interpolation stays intact.
        internal bool Matches(Munition native, WorldMotionState state, FloatingOriginService origin)
        {
            if (native == null || !ReferenceEquals(_munition, native) || !ReferenceEquals(_origin, origin)
                || _resolveTarget == null || !enabled || !gameObject.activeInHierarchy || native.enabled
                || !native.IsLaunched || native.HasExploded || _ownerId != state.Source
                || _targetId != state.Target || _tracking != state.Tracking || _buffer.Count == 0 || !_hasAppliedFlight
                || !Finite(_motorAge) || _motorAge < 0 || !Finite(native.SecondsSinceLaunch)
                || native.SecondsSinceLaunch < 0 || !SameFlight(_acceptedFlight, state)
                || !ValidNativeFlight(native) || Motors(native) == null) return false;
            if (native.Ownship != _resolveTarget(_ownerId) || native.Target != _resolveTarget(_targetId)
                || (native.HasSeeker && native.Seeker.IsTracking != (_tracking && native.Target != null))) return false;
            foreach (var collider in native.GetComponentsInChildren<Collider>(true))
                if (collider.enabled) return false;
            foreach (var motor in Motors(native)) if (motor == null) return false;
            return true;
        }

        internal bool Ensure(Munition native, WorldMotionState state, FloatingOriginService origin, Func<ulong, Target> resolveTarget, double sourceHostTime = 0.0)
        {
            if (native == null || !native.IsLaunched || native.HasExploded
                || !Finite(native.SecondsSinceLaunch) || native.SecondsSinceLaunch < 0) return false;
            if (!ReferenceEquals(_munition, native) || !ReferenceEquals(_origin, origin) || _resolveTarget == null)
                Initialize(native, new MissileLaunchPacket { OwnerTargetId = state.Source, TargetId = state.Target,
                    IsTracking = state.Tracking, HasFlightState = true, SecondsSinceLaunch = state.Age,
                    LaunchPosX = state.X, LaunchPosY = state.Y, LaunchPosZ = state.Z,
                    LaunchVelX = state.Vx, LaunchVelY = state.Vy, LaunchVelZ = state.Vz }, origin, resolveTarget, _hostClock, sourceHostTime);
            native.enabled = false;
            foreach (var collider in native.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
            native.gameObject.SetActive(true);
            enabled = true;
            _ownerId = state.Source;
            _resolveTarget = resolveTarget;
            SetTracking(state.Target, state.Tracking);
            if (!SameFlight(_acceptedFlight, state) || _buffer.Count == 0)
            {
                // Equal-age corrected poses (including prediction adoption) are
                // accepted without inventing a newer canonical world version.
                if (state.Age <= _latestAge) { _buffer.Clear(); _latestAge = -1; }
                AddSnapshot(new MissilePositionSyncPacket { HasFlightState = true, SecondsSinceLaunch = state.Age,
                    PosX = state.X, PosY = state.Y, PosZ = state.Z, VelX = state.Vx, VelY = state.Vy, VelZ = state.Vz,
                    RotX = state.Qx, RotY = state.Qy, RotZ = state.Qz, RotW = state.Qw }, sourceHostTime);
            }
            if (!ValidNativeFlight(native))
                SetNativePose(native, origin.AbsoluteToLocal(state.X, state.Y, state.Z),
                    new Vector3(state.Vx, state.Vy, state.Vz), new Quaternion(state.Qx, state.Qy, state.Qz, state.Qw));
            if (!_hasAppliedFlight) FixedUpdate();
            return Matches(native, state, origin);
        }

        private static bool SameFlight(MissilePositionSyncPacket flight, WorldMotionState state) =>
            flight.HasFlightState && flight.SecondsSinceLaunch == state.Age
            && flight.PosX == state.X && flight.PosY == state.Y && flight.PosZ == state.Z
            && flight.VelX == state.Vx && flight.VelY == state.Vy && flight.VelZ == state.Vz
            && flight.RotX == state.Qx && flight.RotY == state.Qy && flight.RotZ == state.Qz && flight.RotW == state.Qw;

        private static bool ValidNativeFlight(Munition native)
        {
            var position = native.GetUnityPosition(); var velocity = native.GetVelocity(); var rotation = native.GetRotation();
            return IsValidFlightState(new MissilePositionSyncPacket { HasFlightState = true,
                PosX = position.x, PosY = position.y, PosZ = position.z,
                VelX = velocity.x, VelY = velocity.y, VelZ = velocity.z,
                RotX = rotation.x, RotY = rotation.y, RotZ = rotation.z, RotW = rotation.w,
                SecondsSinceLaunch = native.SecondsSinceLaunch });
        }

        private void FixedUpdate()
        {
            if (_munition == null || _munition.HasExploded || _buffer.Count == 0) return;
            double hostNow = _hostClock != null ? _hostClock() : 0.0;
            var sample = _buffer.GetInterpolatedState(Time.fixedTime, hostNow);
            var position = _origin.AbsoluteToLocal(sample.PosX, sample.PosY, sample.PosZ);
            var velocity = new Vector3(sample.VelX, sample.VelY, sample.VelZ);
            var rotation = new Quaternion(sample.RotX, sample.RotY, sample.RotZ, sample.RotW);
            SetNativePose(_munition, position, velocity, rotation);
            float age = Mathf.Max(_motorAge, sample.RemoteTimestamp);
            var motors = Motors(_munition);
            if (motors == null) return;
            foreach (var motor in motors)
                if (motor != null) AdvanceMotor(motor, age - _motorAge, velocity);
            _motorAge = age;
            NativeAge(_munition) = age;
            _munition.Viewable?.UpdateStats(position, velocity, Vector3.zero, 0f);
            RefreshTargets();
            _hasAppliedFlight = true;
        }

        private static void AdvanceMotor(Motor motor, float elapsed, Vector3 velocity)
        {
            // Native Update charges its entire delta to TimeSinceFired on the
            // ignition step. Split a large fresh-body catch-up around that step
            // so a delayed stage cannot burn its waiting time twice. At most
            // three native calls per motor; ordinary physics steps are unchanged.
            float wait = motor.IsPrimed ? motor.TimeUntilFire : 0;
            if (elapsed > Time.fixedDeltaTime && wait > 0 && elapsed >= wait)
            {
                float ignition = Math.Min(Time.fixedDeltaTime, wait);
                float before = wait - ignition;
                if (before > 0) { motor.Update(before, velocity); elapsed -= before; }
                motor.Update(ignition, velocity); elapsed = Math.Max(0, elapsed - ignition);
            }
            if (elapsed > 0) motor.Update(elapsed, velocity);
        }

        internal static void SetNativePose(Munition munition, Vector3 position, Vector3 velocity, Quaternion rotation)
        {
            // Native FixedUpdate reads these fields, not the Transform, on the next step.
            NativePosition(munition) = position + FloatingOrigin.TotalOffset;
            NativeVelocity(munition) = velocity;
            NativeRotation(munition) = rotation;
            munition.transform.SetPositionAndRotation(position, rotation);
        }

        internal static bool IsValidFlightState(MissilePositionSyncPacket p)
        {
            float rotationLength = p.RotX * p.RotX + p.RotY * p.RotY + p.RotZ * p.RotZ + p.RotW * p.RotW;
            return Finite(p.PosX) && Finite(p.PosY) && Finite(p.PosZ)
                && Finite(p.VelX) && Finite(p.VelY) && Finite(p.VelZ)
                && Finite(p.SecondsSinceLaunch) && p.SecondsSinceLaunch >= 0
                && Finite(p.RotX) && Finite(p.RotY) && Finite(p.RotZ) && Finite(p.RotW)
                && rotationLength > 0.5f && rotationLength < 1.5f;
        }

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
