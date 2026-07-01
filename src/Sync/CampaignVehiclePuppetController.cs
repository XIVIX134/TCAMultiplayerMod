using System;
using UnityEngine;
using Falcon.Targeting;
using Falcon.Vehicles;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.Sync
{
    /// <summary>
    /// Host-driven campaign vehicle puppet. The native JVehicle2 movement/capture
    /// loop stays disabled on clients; this controller applies network pose and
    /// ticks turret/launcher presentation so clients can see ground-unit combat.
    /// </summary>
    public sealed class CampaignVehiclePuppetController : MonoBehaviour
    {
        private const string Tag = "CAMPAIGN-VEHICLE";

        private InterpolationBuffer _buffer;
        private FloatingOriginService _originService;
        private JVehicle2 _vehicle;
        private Rigidbody _rb;
        private Vector3 _lastVelocity;
        private float _lastErrorTime;

        public void Initialize(InterpolationBuffer buffer, FloatingOriginService originService)
        {
            _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
            _originService = originService ?? throw new ArgumentNullException(nameof(originService));
            _originService.OriginShifted += HandleOriginShift;

            _vehicle = GetComponent<JVehicle2>() ?? GetComponentInChildren<JVehicle2>(true);
            _rb = GetComponent<Rigidbody>() ?? GetComponentInChildren<Rigidbody>(true);
            if (_vehicle != null)
                _vehicle.enabled = false;
            if (_rb != null)
            {
                _rb.isKinematic = true;
                _rb.useGravity = false;
                _rb.detectCollisions = true;
                _rb.interpolation = RigidbodyInterpolation.None;
            }
        }

        public void StopForDestruction()
        {
            enabled = false;
            if (_originService != null)
            {
                _originService.OriginShifted -= HandleOriginShift;
                _originService = null;
            }
        }

        private void FixedUpdate()
        {
            if (_buffer == null || _originService == null || _vehicle == null)
                return;

            var sample = _buffer.GetInterpolatedState(Time.fixedTime);
            var position = _originService.AbsoluteToLocal(sample.PosX, sample.PosY, sample.PosZ);
            var rotation = new Quaternion(sample.RotX, sample.RotY, sample.RotZ, sample.RotW);
            if (rotation.x == 0f && rotation.y == 0f && rotation.z == 0f && rotation.w == 0f)
                rotation = Quaternion.identity;

            transform.SetPositionAndRotation(position, rotation);
            _vehicle.transform.SetPositionAndRotation(position, rotation);
            if (_rb != null)
            {
                // The rigidbody is kinematic (see Initialize); Unity ignores velocity
                // assignments on kinematic bodies, so we drive pose directly only.
                _rb.position = position;
                _rb.rotation = rotation;
            }

            UpdateNativeReadModels(position, sample);
            TickTurrets();
        }

        private void UpdateNativeReadModels(Vector3 position, InterpolationSample sample)
        {
            try
            {
                var velocity = new Vector3(sample.VelX, sample.VelY, sample.VelZ);
                var acceleration = (velocity - _lastVelocity) / Mathf.Max(Time.fixedDeltaTime, 0.001f);
                _lastVelocity = velocity;

                if (_vehicle.Viewable != null)
                    _vehicle.Viewable.UpdateStats(position, velocity, acceleration, 1f);

                var target = _vehicle.Target ?? _vehicle.GetComponentInChildren<Target>(true);
                if (target != null)
                {
                    target.enabled = true;
                    target.IsDestroyed = false;
                }
            }
            catch (Exception ex)
            {
                if (Time.time - _lastErrorTime > 30f)
                {
                    _lastErrorTime = Time.time;
                    Log.Warning(Tag, $"Vehicle puppet read-model update failed: {ex.Message}");
                }
            }
        }

        private void TickTurrets()
        {
            try
            {
                if (_vehicle.Turrets == null)
                    return;
                float dt = Time.fixedDeltaTime > 0f ? Time.fixedDeltaTime : Time.deltaTime;
                foreach (var turret in _vehicle.Turrets)
                    turret?.Update(dt);
            }
            catch (Exception ex)
            {
                if (Time.time - _lastErrorTime > 30f)
                {
                    _lastErrorTime = Time.time;
                    Log.Warning(Tag, $"Vehicle puppet turret update failed: {ex.Message}");
                }
            }
        }

        private void HandleOriginShift(Vector3 shiftAmount)
        {
            if (_vehicle != null)
                _vehicle.transform.position += shiftAmount;
            if (_rb != null)
                _rb.position += shiftAmount;
        }

        private void OnDestroy()
        {
            if (_originService != null)
                _originService.OriginShifted -= HandleOriginShift;
        }
    }
}
