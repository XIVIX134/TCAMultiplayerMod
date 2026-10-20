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
        private ulong _ownerId, _targetId;
        private bool _tracking;
        private float _latestAge = -1f, _motorAge;

        public void Initialize(Munition munition, MissileLaunchPacket packet, FloatingOriginService origin, Func<ulong, Target> resolveTarget)
        {
            _munition = munition;
            _origin = origin;
            _resolveTarget = resolveTarget;
            _ownerId = packet.OwnerTargetId;
            munition.enabled = false;
            foreach (var collider in munition.GetComponentsInChildren<Collider>())
                collider.enabled = false;
            SetTracking(packet.TargetId, packet.IsTracking);
            var rotation = munition.transform.rotation;
            AddSnapshot(new MissilePositionSyncPacket
            {
                HasFlightState = true, SecondsSinceLaunch = packet.SecondsSinceLaunch,
                PosX = packet.LaunchPosX, PosY = packet.LaunchPosY, PosZ = packet.LaunchPosZ,
                VelX = packet.LaunchVelX, VelY = packet.LaunchVelY, VelZ = packet.LaunchVelZ,
                RotX = rotation.x, RotY = rotation.y, RotZ = rotation.z, RotW = rotation.w
            });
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

        public void AddSnapshot(MissilePositionSyncPacket packet)
        {
            if (!packet.HasFlightState || !IsValidFlightState(packet) || packet.SecondsSinceLaunch <= _latestAge)
                return;
            _latestAge = packet.SecondsSinceLaunch;
            _buffer.AddSample(new InterpolationSample
            {
                PosX = packet.PosX, PosY = packet.PosY, PosZ = packet.PosZ,
                VelX = packet.VelX, VelY = packet.VelY, VelZ = packet.VelZ,
                RotX = packet.RotX, RotY = packet.RotY, RotZ = packet.RotZ, RotW = packet.RotW,
                RemoteTimestamp = packet.SecondsSinceLaunch, LocalReceiveTime = Time.fixedTime
            });
        }

        private void FixedUpdate()
        {
            if (_munition == null || _munition.HasExploded || _buffer.Count == 0) return;
            var sample = _buffer.GetInterpolatedState(Time.fixedTime);
            var position = _origin.AbsoluteToLocal(sample.PosX, sample.PosY, sample.PosZ);
            var velocity = new Vector3(sample.VelX, sample.VelY, sample.VelZ);
            var rotation = new Quaternion(sample.RotX, sample.RotY, sample.RotZ, sample.RotW);
            SetNativePose(_munition, position, velocity, rotation);
            float age = Mathf.Max(_motorAge, sample.RemoteTimestamp);
            foreach (var motor in Motors(_munition))
                motor.Update(age - _motorAge, velocity);
            _motorAge = age;
            NativeAge(_munition) = age;
            _munition.Viewable?.UpdateStats(position, velocity, Vector3.zero, 0f);
            RefreshTargets();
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
