using System;
using Falcon;
using UnityEngine;
using Falcon.Targeting;
using Falcon.Utilities;
using Falcon.Vehicles;
using Falcon.Weapons;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;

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

        // Cached fallback Target lookup. GetComponentInChildren every physics
        // tick is expensive on vehicles without a Target, so failed searches
        // are retried on a ~1s timer (a Target added later is still found).
        private Target _cachedTarget;
        private float _nextTargetSearchTime;

        // Latest host-authoritative per-turret aim/fire state (latest-wins;
        // the native traverse/elevation speed limits below smooth it out).
        private TurretAimState[] _turretStates;
        // Shadows of Turret2's private Azimuth/Elevation — we are the only
        // driver of the puppet's rotators, so these stay authoritative.
        private float[] _shadowAzimuth;
        private float[] _shadowElevation;
        private float[] _errorSeeds;
        private Func<ulong, Target> _resolveTarget;
        private string _airDefenseFormation;
        private readonly CampaignTurretCadence _turretCadence = new CampaignTurretCadence();
        private bool _forceTurretAim = true;

        public void Initialize(InterpolationBuffer buffer, FloatingOriginService originService, Func<ulong, Target> resolveTarget = null)
        {
            _resolveTarget = resolveTarget;
            _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
            // Re-initializing (e.g. re-binding an entity to the same vehicle)
            // must not double-subscribe the origin-shift handler.
            if (_originService != null)
                _originService.OriginShifted -= HandleOriginShift;
            _originService = originService ?? throw new ArgumentNullException(nameof(originService));
            _originService.OriginShifted += HandleOriginShift;
            enabled = true;

            _vehicle = GetComponent<JVehicle2>() ?? GetComponentInChildren<JVehicle2>(true);
            // Re-binding may point us at a different hierarchy; drop the cached
            // Target and search again on the next update.
            _cachedTarget = null;
            _nextTargetSearchTime = 0f;
            _forceTurretAim = true;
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

        /// <summary>Latest per-turret aim from the host's vehicle state packet.</summary>
        public void SetTurretStates(TurretAimState[] states)
        {
            if ((_turretStates?.Length ?? 0) != (states?.Length ?? 0))
                _forceTurretAim = true;
            else if (states != null)
                for (int i = 0; i < states.Length; i++)
                    if (_turretStates[i].Flags != states[i].Flags)
                        _forceTurretAim = true;
            _turretStates = states;
        }

        public void SetAirDefenseFormation(string formationName)
        {
            if (_vehicle == null || string.IsNullOrEmpty(formationName) || _airDefenseFormation == formationName) return;
            if (!GameData.Core.AirDefenseFormations.Data.TryGetValue(formationName, out var data)) return;
            if (!string.IsNullOrEmpty(data.DecorationPath))
            {
                var prefab = GameData.GetResource<GameObject>(data.DecorationPath);
                if (prefab == null) return;
                if (_vehicle.transform.Find(prefab.name + "(Clone)") == null)
                    Instantiate(prefab, _vehicle.transform, worldPositionStays: false);
            }
            _airDefenseFormation = formationName;
        }

        public void StopForDestruction()
        {
            VehicleWeaponPresentation.DeactivateAllRadars(_vehicle);
            enabled = false;
            if (_originService != null)
            {
                _originService.OriginShifted -= HandleOriginShift;
                _originService = null;
            }
        }

        private void FixedUpdate()
        {
            long probeStart = PerfProbe.Enabled ? PerfProbe.Begin() : PerfProbe.DisabledProbe;
            try
            {
                FixedUpdateCore();
            }
            finally
            {
                PerfProbe.EndPuppetVehicle(probeStart);
            }
        }

        private void FixedUpdateCore()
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

            // Host-authoritative fire: never run Turret2.Update here — its
            // autonomous loop (own target acquisition, random aim delays,
            // Perlin error seeds) made every client fight its own private
            // ground war. Instead mirror the host's synced per-turret aim and
            // firing state through the native gun so tracers, muzzle flash,
            // sounds and ballistics all match the host's battle.
            DriveTurrets();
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

                var target = _vehicle.Target;
                if (target == null)
                {
                    // Unity's overloaded null-check also covers a destroyed
                    // cached Target, so respawned vehicles get re-searched.
                    if (_cachedTarget == null && Time.time >= _nextTargetSearchTime)
                    {
                        _nextTargetSearchTime = Time.time + 1f;
                        _cachedTarget = _vehicle.GetComponentInChildren<Target>(true);
                    }
                    target = _cachedTarget;
                }
                if (target != null)
                {
                    if (!target.enabled)
                        target.enabled = true;
                    if (target.IsDestroyed)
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

        private void DriveTurrets()
        {
            var turrets = _vehicle.Turrets;
            if (turrets == null || turrets.Count == 0)
                return;

            if (_shadowAzimuth == null || _shadowAzimuth.Length < turrets.Count)
            {
                _shadowAzimuth = new float[turrets.Count];
                _shadowElevation = new float[turrets.Count];
                _errorSeeds = new float[turrets.Count];
                for (int i = 0; i < turrets.Count; i++)
                    _errorSeeds[i] = UnityEngine.Random.Range(0f, 1000f);
            }

            float dt = Time.fixedDeltaTime > 0f ? Time.fixedDeltaTime : Time.deltaTime;
            bool firing = false, engaged = false;
            if (_turretStates != null)
                foreach (var state in _turretStates)
                {
                    firing |= state.IsFiring;
                    engaged |= state.IsEngaged;
                }
            var camera = Falcon.Game2.FlightGame.Instance?.Cameras?.ActiveCamera;
            float distanceSquared = camera != null
                ? (camera.transform.position - transform.position).sqrMagnitude : 0f;
            bool updateAim = _turretCadence.Step(dt, _forceTurretAim, firing, engaged,
                distanceSquared, out float aimDelta);
            _forceTurretAim = false;
            for (int i = 0; i < turrets.Count; i++)
            {
                var turret = turrets[i];
                if (turret == null || turret.Parent == null
                    || turret.RotatorAzimuth == null || turret.RotatorElevation == null)
                    continue;

                var aim = (_turretStates != null && i < _turretStates.Length)
                    ? _turretStates[i]
                    : default(TurretAimState);
                try
                {
                    DriveTurret(turret, aim, i, aimDelta, dt, updateAim);
                }
                catch (Exception ex)
                {
                    if (Time.time - _lastErrorTime > 30f)
                    {
                        _lastErrorTime = Time.time;
                        Log.Warning(Tag, $"Vehicle puppet turret drive failed: {ex.Message}");
                    }
                }
            }
        }

        // Mirrors the aiming/firing half of native Turret2.Update, minus target
        // acquisition and the random on-target delays — engagement and firing
        // decisions come from the host.
        private void DriveTurret(Turret2 turret, TurretAimState aim, int index,
            float dt, float gunDelta, bool updateAim)
        {
            // Radar/launcher state and gun timing remain full rate; only cosmetic aim is throttled.
            VehicleWeaponPresentation.Apply(turret, aim, _resolveTarget);
            var gun = turret.Gun;
            if (!updateAim)
            {
                if (gun != null)
                {
                    gun.IsFiring = aim.IsEngaged && aim.IsFiring;
                    gun.Update(Time.timeAsDouble, gunDelta);
                }
                return;
            }
            var motion = turret.Data.Motion;

            if (!aim.IsEngaged)
            {
                // Native idle branch: slew back to rest, wind the gun down.
                _shadowAzimuth[index] = Mathf.MoveTowardsAngle(_shadowAzimuth[index], 0f, motion.TraverseSpeed * dt);
                _shadowElevation[index] = Mathf.MoveTowardsAngle(_shadowElevation[index], 0f, motion.ElevationSpeed * dt);
                turret.RotatorAzimuth.localRotation = Quaternion.AngleAxis(_shadowAzimuth[index], Vector3.up);
                turret.RotatorElevation.localRotation = Quaternion.AngleAxis(-_shadowElevation[index], Vector3.right);
                if (gun != null)
                {
                    gun.IsFiring = false;
                    gun.Update(Time.timeAsDouble, gunDelta);
                }
                return;
            }

            Vector3 aimTarget = transform.position
                + new Vector3(aim.AimOffsetX, aim.AimOffsetY, aim.AimOffsetZ);
            Vector3 aimVelocity = new Vector3(aim.AimVelX, aim.AimVelY, aim.AimVelZ);

            // Native air-target wobble, with a local seed: the error magnitude
            // matches the host's so AAA sprays around the target instead of
            // converging with impossible accuracy.
            if (aim.IsAirTarget && !turret.Data.Error.HasNoError())
            {
                Vector3 noise = Perlin.NoiseVec3(_errorSeeds[index], Time.time * turret.Data.Error.OffsetSpeed);
                float error = Maths.Remap(
                    value: Vector3.Distance(aimTarget, turret.Parent.position) - turret.Data.Error.EffectiveRange,
                    fromLow: turret.Data.Error.EffectiveRange,
                    fromHigh: turret.Data.Error.FalloffRange,
                    toLow: 0f,
                    toHigh: turret.Data.Error.FalloffError);
                aimTarget += noise * error;
            }

            Vector3 aimPoint = gun != null
                ? CalculateBallisticAimPoint(gun, aimTarget, aimVelocity)
                : aimTarget;
            if (aim.IsAirTarget)
            {
                float terrainHeight = TerrainTools.GetTerrainHeightAtPosition(aimPoint);
                aimPoint.y = Mathf.Max(terrainHeight + turret.Data.Error.MinHeight, aimPoint.y);
            }

            // Native traverse/elevation drive (Turret2.Update aiming block).
            Vector3 up = turret.Parent.up;
            Vector3 flat = Vector3.ProjectOnPlane(aimPoint - turret.RotatorElevation.position, up);
            if (motion.IsTraverseLimited)
            {
                float azimuth = Vector3.SignedAngle(turret.Parent.forward, flat, up);
                azimuth = Mathf.Clamp(azimuth, 0f - motion.LeftLimit, motion.RightLimit);
                _shadowAzimuth[index] = Mathf.MoveTowards(_shadowAzimuth[index], azimuth, motion.TraverseSpeed * dt);
                turret.RotatorAzimuth.localRotation = Quaternion.AngleAxis(_shadowAzimuth[index], Vector3.up);
            }
            else if (flat.sqrMagnitude > 1e-6f && turret.RotatorAzimuth.forward.sqrMagnitude > 1e-6f)
            {
                turret.RotatorAzimuth.rotation = Quaternion.RotateTowards(
                    Quaternion.LookRotation(turret.RotatorAzimuth.forward, up),
                    Quaternion.LookRotation(flat, up),
                    motion.TraverseSpeed * dt);
                _shadowAzimuth[index] = Vector3.SignedAngle(turret.Parent.forward, flat, up);
            }

            Vector3 localDir = turret.RotatorAzimuth.InverseTransformDirection(aimPoint - turret.RotatorElevation.position);
            float elevation = Vector3.Angle(Vector3.ProjectOnPlane(localDir, Vector3.up), localDir)
                * Mathf.Sign(localDir.y);
            elevation = Mathf.Clamp(elevation, 0f - motion.Depression, motion.Elevation);
            _shadowElevation[index] = Mathf.MoveTowards(_shadowElevation[index], elevation, motion.ElevationSpeed * dt);
            turret.RotatorElevation.localRotation = Quaternion.AngleAxis(0f - _shadowElevation[index], Vector3.right);

            if (gun == null)
                return;

            // Puppet guns are cosmetic — keep them fed so they never run dry
            // ahead of the host's real ones.
            if (gun.UseAmmo && gun.Ammo <= 0)
                gun.Reload();

            gun.UseAimAssist = true;
            gun.AimAssistAngle = 2.5f;
            Vector3 burstPosition = aimTarget;
            if (turret.Data.Firing.UseTimedFuze)
            {
                float timeToImpact = gun.GetTimeToImpactPosition(gun.GetFirePoint().position, aimTarget);
                burstPosition += aimVelocity * timeToImpact;
            }
            gun.SetAimPosition(aimPoint, burstPosition);
            gun.IsFiring = aim.IsFiring;
            gun.Update(Time.timeAsDouble, gunDelta);
        }

        // Native Turret2.CalculateBallisticAimPoint (private) replicated with
        // the same public GunCalculator math; Update always requests low angle.
        private static Vector3 CalculateBallisticAimPoint(Gun2 gun, Vector3 aimTarget, Vector3 aimVelocity)
        {
            Vector3 firePos = gun.GetFirePoint().position;
            Vector3 lead = GunCalculator.ComputeGunLead(
                aimTarget, aimVelocity, firePos, Vector3.zero, gun.GunData.Gun.MuzzleVelocity);
            float bulletGravity = gun.AmmoBelt.PeekNextBullet().Gravity;
            if (bulletGravity > 0f)
            {
                var (solutions, lowAngle, _) = GunCalculator.GetBallisticAngle(
                    firePos, gun.GunData.Gun.MuzzleVelocity, lead,
                    Mathf.Abs(bulletGravity * Physics.gravity.y));
                if (solutions == 0)
                    return lead;
                return firePos + lowAngle;
            }
            return lead;
        }

        private void HandleOriginShift(Vector3 shiftAmount)
        {
            // FloatingOrigin.MoveRootTransforms already shifts every root GameObject
            // before OnOriginShiftFinished fires, and FixedUpdate re-derives local pose
            // from _originService.AbsoluteToLocal(...). Adding shiftAmount to
            // transform/rigidbody here double-shifted ground puppets off the map.
            _forceTurretAim = true;
        }

        private void OnDestroy()
        {
            if (_originService != null)
                _originService.OriginShifted -= HandleOriginShift;
        }
    }

    internal sealed class CampaignTurretCadence
    {
        private float _elapsed;

        internal bool Step(float delta, bool force, bool firing, bool engaged,
            float distanceSquared, out float aimDelta)
        {
            _elapsed += delta;
            float interval = !engaged ? 0.2f : distanceSquared > 3000f * 3000f ? 0.1f : 0f;
            if (force || firing || _elapsed + 0.00001f >= interval)
            {
                aimDelta = _elapsed;
                _elapsed = 0;
                return true;
            }
            aimDelta = 0;
            return false;
        }
    }
}
