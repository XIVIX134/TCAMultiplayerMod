using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using UnityEngine;
using Falcon.Controls;
using Falcon.Damage;
using Falcon.Effects;
using Falcon.UniversalAircraft;
using Falcon.Targeting;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.Sync
{
    /// <summary>Applies interpolated state from InterpolationBuffer to a remote aircraft clone.</summary>
    public class RemoteAircraftController : MonoBehaviour
    {
        private const string Tag = "REMOTE";
        private static readonly bool EnableVisualChildSmoothing = false;

        private InterpolationBuffer _buffer;
        private FloatingOriginService _originService;
        private Func<double> _hostClock;
        private Rigidbody _rb;
        private UniAircraft _aircraft;
        private float _lastInterpDiagnosticTime;
        private float _lastDriftDiagnosticTime;
        private Vector3 _lastAppliedPosition;
        private Quaternion _lastAppliedRotation = Quaternion.identity;
        private bool _hasAppliedPose;
        private float _maxAppliedStep;
        private float _stepSum;
        private int _stepCount;
        private float _maxExpectedStep;
        private float _expectedStepSum;
        private float _maxJitterError;
        private float _jitterErrorSum;
        private float _maxAlongVelocityError;
        private float _maxLateralError;
        private float _maxSmoothingCorrection;
        private float _smoothingCorrectionSum;
        private float _maxAppliedAngleStep;
        private float _angleStepSum;
        private int _angleStepCount;
        private float _maxRendererStep;
        private float _maxRendererOffsetChange;
        private float _maxRendererSizeChange;
        private float _lastImmediateMotionLogTime;
        private float _lastDebugMotionLogTime;
        private Vector3 _lastRendererCenter;
        private Vector3 _lastRendererOffset;
        private Vector3 _lastRendererSize;
        private bool _hasRendererCenter;
        private RemoteMotionDebugVisualizer _debugVisualizer;
        private float _lastAppliedStepAlongVelocity;
        private float _lastExternalDriftAlongVelocity;
        private int _appliedVelocityAxisSignFlips;
        private int _externalVelocityAxisSignFlips;
        private Vector3 _smoothedPosition;
        private Quaternion _smoothedRotation = Quaternion.identity;
        private bool _hasSmoothedPose;
        private Vector3 _lastSampleVelocity;
        private double _lastPresentationUpdateTime;
        private Vector3 _lastCameraRelativePosition;
        private bool _hasCameraRelativePosition;
        private float _lastCameraRelativeAlongVelocity;
        private int _cameraRelativeSignFlips;
        private float _maxCameraRelativeStep;
        private Vector3 _lastNativeStateVelocity;
        private float _lastNativeStateErrorTime;
        private Transform[] _visualSmoothingTransforms;
        private Vector3[] _visualSmoothingBaseLocalPositions;
        private Quaternion[] _visualSmoothingBaseLocalRotations;
        private bool _visualSmoothingInitialized;

        private bool _afterburnerActive, _gearDown = true, _flapsDown;
        private bool _isFiring, _isFlareFiring, _isChaffFiring;

        private float _throttle, _pitch, _roll, _yaw;
        private float _nozzleAngle, _speedKIAS, _brakeState;
        private float _flapAngle;
        private int _lastFlapUpdateFrame = -1;
        private bool _isWeightOnWheels;


        // EngineFX access (Falcon.Effects.EngineFX is a public class, referenced at
        // compile time like the other Falcon types in this file). Public members
        // (Startup/SetThrottle/SetAfterburner) are called directly; the private
        // per-frame members go through open-instance delegates compiled once per
        // process. The MethodInfo/FieldInfo mirrors are kept as reflection fallbacks
        // in case delegate creation fails on an unexpected runtime. These caches are
        // bound to the EngineFX *type* only — never to a component instance — so
        // they cannot go stale across respawns; per-clone instance lists below are
        // rebuilt from scratch in Initialize() on every spawn.
        private static FieldInfo _efxRunning, _efxHasAfterburner;
        private static MethodInfo _efxConfigureAfterburner, _efxUpdateAfterburnerMesh, _efxUpdate;
        private static Action<EngineFX> _efxUpdateFast, _efxConfigureAfterburnerFast;
        private static Action<EngineFX, float> _efxUpdateAfterburnerMeshFast;
        private static Func<EngineFX, bool> _efxGetHasAfterburnerFast;
        private static readonly object BoxedTrue = true;
        private static bool _efxAccessorsBuilt;
        private readonly List<EngineFX> _engineFXComponents = new List<EngineFX>();
        private readonly HashSet<EngineFX> _startedEngineFX = new HashSet<EngineFX>();
        // Reused argument buffer for the reflection fallback path only (no per-frame
        // object[] allocation even when delegates are unavailable).
        private readonly object[] _efxFloatArg = new object[1];
        private Renderer[] _renderers;

        private static Type _animPartType;
        private readonly List<UniAnimatedPart> _animatedParts = new List<UniAnimatedPart>();

        // Scratch FlightInput fed to UniAnimatedPart.UpdateAutomatic. FlightInput is
        // a public struct (already used typed in ApplyRemoteFlightControls), so the
        // old reflection dummy object + 8 boxed SetValue calls per frame are
        // unnecessary. Constructed exactly like the old dummy: FlightInput(true).
        private FlightInput _partsFlightInput = new FlightInput(true);

        private SwingWings _swingWings;
        private readonly List<Falcon.Vehicles.SpinningPart> _spinningParts =
            new List<Falcon.Vehicles.SpinningPart>();
        private bool _lightsOn = true; // native default after aircraft init

        private const float GearDebounceSeconds = 0.4f;
        private bool _hasAppliedGearState;
        private bool _hasReceivedGearFlag;
        private bool _pendingGearDown = true;
        private float _pendingGearDownSince;
        private float _lastGearErrorTime;
        private float _lastGearDiagnosticTime;

        private readonly List<ParticleSystem> _muzzleFlashSystems = new List<ParticleSystem>();
        private bool _wasFiringPrevFrame;
        private bool _wasFlareFiringPrevFrame;
        private bool _wasChaffFiringPrevFrame;

        private CountermeasureLauncher _countermeasures;
        internal bool WorldCountermeasures;
        private bool _cmInitialized, _reflectionInitialized;

        /// <summary>Called by RemoteAircraftManager after instantiation.</summary>
        public void Initialize(InterpolationBuffer buffer, FloatingOriginService originService, Func<double> hostClock = null)
        {
            _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
            _originService = originService ?? throw new ArgumentNullException(nameof(originService));
            _hostClock = hostClock;
            _originService.OriginShifted += HandleOriginShift;

            _rb = GetComponent<Rigidbody>();
            _aircraft = GetComponentInParent<UniAircraft>() ?? GetComponentInChildren<UniAircraft>(true);
            if (_rb != null)
            {
                // DYNAMIC network puppet: velocity writes must be legal because native
                // systems read Rigidbody.velocity (Target → missile guidance, Viewable →
                // cameras, FreeWheel/WheelAudio/GearSlip). A kinematic body always reads
                // zero. Nothing fights our control — UniAircraft is disabled on clones
                // and the full pose + velocity is re-asserted every FixedUpdate.
                _rb.isKinematic = false;
                _rb.useGravity = false;
                _rb.drag = 0f;
                _rb.angularDrag = 0f;
                // Interpolation must stay OFF to match native aircraft (the game never
                // enables it). Render-rate smoothing of this body would make it jitter
                // against TCA's FixedUpdate-stepping cameras and world.
                _rb.interpolation = RigidbodyInterpolation.None;
                _rb.detectCollisions = true;
            }

            InitializeReflection();
            _renderers = GetComponentsInChildren<Renderer>(true);
            FindEngineFXComponents();
            FindMuzzleFlashSystems();
            FindNativeAnimationComponents();
            InitializeVisualSmoothingTargets();
            SetAfterburnerState(false);
            LogVisualDiagnostics();
            Log.Info(Tag, "RemoteAircraftController initialized");
        }

        internal void SetHostClock(Func<double> hostClock)
        {
            _hostClock = hostClock;
        }

        private void HandleOriginShift(Vector3 shiftAmount)
        {
            if (_hasAppliedPose)
                _lastAppliedPosition += shiftAmount;
            if (_hasSmoothedPose)
                _smoothedPosition += shiftAmount;
            if (_hasRendererCenter)
                _lastRendererCenter += shiftAmount;

            _maxAppliedStep = 0f;
            _stepSum = 0f;
            _stepCount = 0;
            _maxExpectedStep = 0f;
            _expectedStepSum = 0f;
            _maxJitterError = 0f;
            _jitterErrorSum = 0f;
            _maxAlongVelocityError = 0f;
            _maxLateralError = 0f;
            _maxSmoothingCorrection = 0f;
            _smoothingCorrectionSum = 0f;
            _maxAppliedAngleStep = 0f;
            _angleStepSum = 0f;
            _angleStepCount = 0;
            _maxRendererStep = 0f;
            _maxRendererOffsetChange = 0f;
            _maxRendererSizeChange = 0f;
            _lastDriftDiagnosticTime = Time.time;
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
                PerfProbe.EndPuppetAircraft(probeStart);
            }
        }

        private void FixedUpdateCore()
        {
            // The pose MUST be driven on the physics timeline. TCA renders its whole
            // world on that timeline: every camera moves in FixedUpdate (FalconChaseCam,
            // FalconCockpitCamera, ...) and native aircraft are force-driven rigidbodies
            // with interpolation off, so everything the player sees only moves when a
            // physics step runs. A remote pose that advances smoothly every render frame
            // sweeps forward and snaps back relative to that stepping camera — a sawtooth
            // of (speed x fixedDeltaTime) meters along the velocity axis, perceived as
            // severe fore/aft jitter even though its world-space motion is perfectly smooth.
            UpdateInterpolatedPose(Time.fixedTimeAsDouble);
            UpdateNativeFlightState();
        }

        /// <summary>
        /// Feeds native flight state that the disabled UniAircraft would normally update.
        /// Wingtip vortices, flyover dust, gauges, gear logic, and the chase camera all
        /// read FlightStats/Viewable — without this they see zeros and never trigger.
        /// </summary>
        private void UpdateNativeFlightState()
        {
            if (_aircraft == null || _rb == null)
                return;

            try
            {
                // FlightStats reads transform + rigidbody (velocity is correct now that
                // the body is dynamic). Null environment = no wind, which is fine for
                // display purposes.
                _aircraft.FlightStats?.UpdateFlightStats(transform, _rb, null, Time.fixedDeltaTime);

                // Viewable feeds the external/chase cameras and view switching.
                var viewable = _aircraft.Viewable;
                if (viewable != null)
                {
                    Vector3 velocity = _rb.velocity;
                    Vector3 acceleration = (velocity - _lastNativeStateVelocity) / Time.fixedDeltaTime;
                    _lastNativeStateVelocity = velocity;
                    viewable.UpdateStats(transform.position, velocity, acceleration,
                        _aircraft.FlightStats?.PitchGSmooth ?? 1f);
                }
            }
            catch (Exception ex)
            {
                if (Time.time - _lastNativeStateErrorTime > 30f)
                {
                    _lastNativeStateErrorTime = Time.time;
                    Log.Warning(Tag, $"Native flight state update failed: {ex.Message}");
                }
            }
        }

        private void Update()
        {
            UpdateGunFireEffects();
            UpdateCountermeasures();
        }

        private void LateUpdate()
        {
            RemoteMotionDebug.Poll();
            DiagnoseExternalTransformDrift();
            // Camera-relative motion is what the player actually perceives — track it
            // at render rate. World-space smoothness metrics cannot see this.
            if (RemoteMotionDebug.Enabled)
                TrackCameraRelativeMotion();

            // UniAircraft.Update resets pilot-bypassed controls. Re-apply after it
            // so engine state, afterburners, and VTOL visuals match the remote owner.
            UpdateControlSurfaces();
            UpdateEngineThrottle();
        }

        private void UpdateInterpolatedPose(double localTime)
        {
            if (_buffer == null || _originService == null) return;

            double hostNow = _hostClock != null ? _hostClock() : 0.0;
            var sample = _buffer.GetInterpolatedState(localTime, hostNow);
            var localPos = _originService.AbsoluteToLocal(sample.PosX, sample.PosY, sample.PosZ);
            var rotation = NormalizeRotation(new Quaternion(sample.RotX, sample.RotY, sample.RotZ, sample.RotW));
            var sampleVelocity = new Vector3(sample.VelX, sample.VelY, sample.VelZ);
            var sampleAngularVelocity = new Vector3(sample.AngVelX, sample.AngVelY, sample.AngVelZ);
            var prePosePosition = transform.position;
            var prePoseRotation = transform.rotation;
            var rbPositionBefore = _rb != null ? _rb.position : prePosePosition;
            var rbVelocityBefore = _rb != null ? _rb.velocity : Vector3.zero;
            var rbAngularVelocityBefore = _rb != null ? _rb.angularVelocity : Vector3.zero;
            bool hadAppliedPose = _hasAppliedPose;
            var previousAppliedPosition = _lastAppliedPosition;
            float presentationDeltaTime = GetPresentationDeltaTime(localTime);
            var smoothedPosition = ComputeSmoothedPosition(
                localPos,
                rotation,
                sampleVelocity,
                presentationDeltaTime,
                hadAppliedPose,
                previousAppliedPosition);
            var smoothedRotation = ComputeSmoothedRotation(rotation, presentationDeltaTime);

            if (_rb != null)
            {
                _rb.position = localPos;
                _rb.rotation = rotation;
                // The body is dynamic (see Initialize), so these writes are legal and
                // native readers (Target, Viewable, FlightStats, wheel/audio helpers)
                // see the real networked velocity. Physics integration between our
                // FixedUpdate corrections continues this motion, which is exactly the
                // networked trajectory.
                if (!_rb.isKinematic)
                {
                    _rb.velocity = sampleVelocity;
                    _rb.angularVelocity = sampleAngularVelocity;
                }
            }

            transform.SetPositionAndRotation(localPos, rotation);
            ApplyVisualSmoothing(localPos, rotation, smoothedPosition, smoothedRotation);

            UpdateDebugDiagnostics(
                prePosePosition,
                prePoseRotation,
                rbPositionBefore,
                rbVelocityBefore,
                rbAngularVelocityBefore,
                previousAppliedPosition,
                hadAppliedPose,
                localPos,
                rotation,
                smoothedPosition,
                sample);

            TrackAppliedStep(localPos, sampleVelocity, presentationDeltaTime, smoothedPosition);
            TrackAppliedRotation(rotation);
            // Renderer-bounds tracking iterates every renderer on the aircraft —
            // too expensive to run per frame outside of motion debugging.
            if (RemoteMotionDebug.Enabled)
                TrackRendererMotion(localPos);
            _lastAppliedPosition = localPos;
            _lastAppliedRotation = rotation;
            _hasAppliedPose = true;
            _lastSampleVelocity = sampleVelocity;

            LogInterpolationDiagnostics(localPos, sample);

            _throttle = sample.Throttle; _pitch = sample.Pitch;
            _roll = sample.Roll; _yaw = sample.Yaw;
            _nozzleAngle = sample.NozzleAngle; _speedKIAS = sample.SpeedKIAS;
            _brakeState = sample.BrakeState;
            ApplyFlags(sample.Flags);
        }

        private float GetPresentationDeltaTime(double localTime)
        {
            if (_lastPresentationUpdateTime <= 0f)
            {
                _lastPresentationUpdateTime = localTime;
                return Time.deltaTime > 0f ? Time.deltaTime : 1f / 60f;
            }

            float dt = (float)(localTime - _lastPresentationUpdateTime);
            _lastPresentationUpdateTime = localTime;
            if (dt <= 0f || float.IsNaN(dt) || float.IsInfinity(dt))
                return Time.deltaTime > 0f ? Time.deltaTime : 1f / 60f;
            return Mathf.Min(dt, 0.10f);
        }

        private Vector3 ComputeSmoothedPosition(
            Vector3 authoritativePosition,
            Quaternion authoritativeRotation,
            Vector3 sampleVelocity,
            float deltaTime,
            bool hadAppliedPose,
            Vector3 previousAppliedPosition)
        {
            bool smoothingEnabled = EnableVisualChildSmoothing
                && (ModConfig.RemoteVelocityAwareSmoothingEnabled?.Value ?? true);
            if (!smoothingEnabled || !hadAppliedPose)
            {
                _smoothedPosition = authoritativePosition;
                _smoothedRotation = authoritativeRotation;
                _hasSmoothedPose = true;
                return authoritativePosition;
            }

            if (!_hasSmoothedPose)
            {
                _smoothedPosition = previousAppliedPosition;
                _hasSmoothedPose = true;
            }

            Vector3 expectedVelocity = sampleVelocity.sqrMagnitude > 0.01f
                ? sampleVelocity
                : _lastSampleVelocity;

            _smoothedPosition += expectedVelocity * deltaTime;

            float smoothingTime = ModConfig.RemoteVelocityAwareSmoothingTimeSeconds?.Value ?? 0.12f;
            smoothingTime = Mathf.Clamp(smoothingTime, 0.03f, 0.50f);
            float alpha = 1f - Mathf.Exp(-deltaTime / smoothingTime);
            _smoothedPosition = Vector3.Lerp(_smoothedPosition, authoritativePosition, alpha);

            float maxOffset = ModConfig.RemoteVisualSmoothingMaxOffsetMeters?.Value ?? 2f;
            maxOffset = Mathf.Clamp(maxOffset, 0.25f, 10f);
            Vector3 offset = _smoothedPosition - authoritativePosition;
            if (offset.magnitude > maxOffset)
                _smoothedPosition = authoritativePosition + offset.normalized * maxOffset;

            return _smoothedPosition;
        }

        private Quaternion ComputeSmoothedRotation(Quaternion authoritativeRotation, float deltaTime)
        {
            bool smoothingEnabled = EnableVisualChildSmoothing
                && (ModConfig.RemoteVelocityAwareSmoothingEnabled?.Value ?? true);
            if (!smoothingEnabled || !_hasSmoothedPose)
            {
                _smoothedRotation = authoritativeRotation;
                return authoritativeRotation;
            }

            float smoothingTime = ModConfig.RemoteVelocityAwareSmoothingTimeSeconds?.Value ?? 0.12f;
            smoothingTime = Mathf.Clamp(smoothingTime, 0.03f, 0.50f);
            float alpha = 1f - Mathf.Exp(-deltaTime / smoothingTime);
            _smoothedRotation = Quaternion.Slerp(_smoothedRotation, authoritativeRotation, alpha);
            return _smoothedRotation;
        }

        private void TrackAppliedStep(
            Vector3 localPos,
            Vector3 sampleVelocity,
            float deltaTime,
            Vector3 smoothedPosition)
        {
            if (!_hasAppliedPose)
                return;

            Vector3 actualStep = localPos - _lastAppliedPosition;
            float step = actualStep.magnitude;
            if (step > _maxAppliedStep)
                _maxAppliedStep = step;
            _stepSum += step;
            _stepCount++;

            float expectedStep = sampleVelocity.magnitude * Mathf.Max(0f, deltaTime);
            if (expectedStep > _maxExpectedStep)
                _maxExpectedStep = expectedStep;
            _expectedStepSum += expectedStep;

            Vector3 expectedDelta = sampleVelocity * Mathf.Max(0f, deltaTime);
            Vector3 error = actualStep - expectedDelta;
            float jitterError = error.magnitude;
            if (jitterError > _maxJitterError)
                _maxJitterError = jitterError;
            _jitterErrorSum += jitterError;

            Vector3 axis = sampleVelocity.sqrMagnitude > 0.01f
                ? sampleVelocity.normalized
                : transform.forward;
            float alongError = Mathf.Abs(Vector3.Dot(error, axis));
            float lateralError = (error - axis * Vector3.Dot(error, axis)).magnitude;
            if (alongError > _maxAlongVelocityError)
                _maxAlongVelocityError = alongError;
            if (lateralError > _maxLateralError)
                _maxLateralError = lateralError;

            float smoothingCorrection = Vector3.Distance(localPos, smoothedPosition);
            if (smoothingCorrection > _maxSmoothingCorrection)
                _maxSmoothingCorrection = smoothingCorrection;
            _smoothingCorrectionSum += smoothingCorrection;
        }

        private void TrackAppliedRotation(Quaternion rotation)
        {
            if (!_hasAppliedPose)
                return;

            float angleStep = Quaternion.Angle(rotation, _lastAppliedRotation);
            if (angleStep > _maxAppliedAngleStep)
                _maxAppliedAngleStep = angleStep;
            _angleStepSum += angleStep;
            _angleStepCount++;

            if (angleStep > 25f && Time.time - _lastImmediateMotionLogTime > 0.25f)
            {
                _lastImmediateMotionLogTime = Time.time;
                Log.Warning(Tag, $"Immediate rotation jump: angleStep={angleStep:F1}deg " +
                                 $"pos={transform.position} euler={rotation.eulerAngles}");
            }
        }

        private void TrackRendererMotion(Vector3 rootPosition)
        {
            if (!TryGetRendererBounds(out var bounds))
                return;

            var center = bounds.center;
            var offset = center - rootPosition;
            if (_hasRendererCenter)
            {
                float rendererStep = Vector3.Distance(center, _lastRendererCenter);
                float offsetChange = Vector3.Distance(offset, _lastRendererOffset);
                float sizeChange = Vector3.Distance(bounds.size, _lastRendererSize);
                if (rendererStep > _maxRendererStep)
                    _maxRendererStep = rendererStep;
                if (offsetChange > _maxRendererOffsetChange)
                    _maxRendererOffsetChange = offsetChange;
                if (sizeChange > _maxRendererSizeChange)
                    _maxRendererSizeChange = sizeChange;

                if ((rendererStep > 25f || offsetChange > 5f || sizeChange > 10f) && Time.time - _lastImmediateMotionLogTime > 0.25f)
                {
                    _lastImmediateMotionLogTime = Time.time;
                    Log.Warning(Tag, $"Immediate renderer jump: rendererStep={rendererStep:F2}m " +
                                     $"offsetChange={offsetChange:F2}m sizeChange={sizeChange:F2}m " +
                                     $"rootStep={Vector3.Distance(rootPosition, _lastAppliedPosition):F2}m " +
                                     $"root={rootPosition} rendererCenter={center} offset={offset} size={bounds.size}");
                }
            }

            _lastRendererCenter = center;
            _lastRendererOffset = offset;
            _lastRendererSize = bounds.size;
            _hasRendererCenter = true;
        }

        private void InitializeVisualSmoothingTargets()
        {
            if (!EnableVisualChildSmoothing)
            {
                _visualSmoothingTransforms = new Transform[0];
                _visualSmoothingBaseLocalPositions = new Vector3[0];
                _visualSmoothingBaseLocalRotations = new Quaternion[0];
                _visualSmoothingInitialized = true;
                Log.Info(Tag, "Visual child smoothing disabled");
                return;
            }

            var targets = new List<Transform>();
            foreach (var renderer in GetComponentsInChildren<Renderer>(true))
            {
                if (!IsTrackedVisualRenderer(renderer))
                    continue;

                var visualRoot = FindVisualSmoothingRoot(renderer.transform);
                if (visualRoot == null || visualRoot == transform)
                    continue;
                if (HasAuthorityComponentInSubtree(visualRoot))
                    continue;
                if (!targets.Contains(visualRoot))
                    targets.Add(visualRoot);
            }

            _visualSmoothingTransforms = targets.ToArray();
            _visualSmoothingBaseLocalPositions = new Vector3[_visualSmoothingTransforms.Length];
            _visualSmoothingBaseLocalRotations = new Quaternion[_visualSmoothingTransforms.Length];
            for (int i = 0; i < _visualSmoothingTransforms.Length; i++)
            {
                _visualSmoothingBaseLocalPositions[i] = _visualSmoothingTransforms[i].localPosition;
                _visualSmoothingBaseLocalRotations[i] = _visualSmoothingTransforms[i].localRotation;
            }

            _visualSmoothingInitialized = true;
            Log.Info(Tag, $"Visual smoothing targets: {_visualSmoothingTransforms.Length}");
        }

        private Transform FindVisualSmoothingRoot(Transform child)
        {
            if (child == null)
                return null;

            Transform candidate = child;
            Transform current = child;
            while (current != null && current.parent != null && current.parent != transform)
            {
                if (HasAuthorityComponent(current))
                    break;

                candidate = current.parent;
                current = current.parent;
            }

            if (candidate == transform || HasAuthorityComponent(candidate))
                return HasAuthorityComponent(child) ? null : child;
            return candidate;
        }

        private static bool HasAuthorityComponent(Transform t)
        {
            if (t == null)
                return false;

            return t.GetComponent<Rigidbody>() != null
                || t.GetComponent<Collider>() != null
                || t.GetComponent<Damageable>() != null
                || t.GetComponent<Target>() != null;
        }

        private static bool HasAuthorityComponentInSubtree(Transform t)
        {
            if (t == null)
                return true;

            return t.GetComponentInChildren<Rigidbody>(true) != null
                || t.GetComponentInChildren<Collider>(true) != null
                || t.GetComponentInChildren<Damageable>(true) != null
                || t.GetComponentInChildren<Target>(true) != null;
        }

        private void ApplyVisualSmoothing(
            Vector3 authoritativePosition,
            Quaternion authoritativeRotation,
            Vector3 smoothedPosition,
            Quaternion smoothedRotation)
        {
            // Child-offset smoothing can split cockpit/canopy/model subtrees from
            // the authoritative aircraft root on some aircraft hierarchies.
            ResetVisualSmoothingTargets();
        }

        private void ResetVisualSmoothingTargets()
        {
            if (!_visualSmoothingInitialized || _visualSmoothingTransforms == null)
                return;

            for (int i = 0; i < _visualSmoothingTransforms.Length; i++)
            {
                var target = _visualSmoothingTransforms[i];
                if (target == null)
                    continue;
                target.localPosition = _visualSmoothingBaseLocalPositions[i];
                target.localRotation = _visualSmoothingBaseLocalRotations[i];
            }
        }

        private bool TryGetRendererBounds(out Bounds bounds)
        {
            bounds = new Bounds(transform.position, Vector3.zero);
            if (_renderers == null || _renderers.Length == 0)
                return false;

            bool hasBounds = false;
            foreach (var renderer in _renderers)
            {
                if (!IsTrackedVisualRenderer(renderer))
                    continue;

                if (!hasBounds)
                {
                    bounds = renderer.bounds;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(renderer.bounds);
                }
            }

            if (!hasBounds)
                return false;

            return true;
        }

        private static bool IsTrackedVisualRenderer(Renderer renderer)
        {
            if (renderer == null || !renderer.enabled)
                return false;

            if (renderer is ParticleSystemRenderer || renderer is TrailRenderer || renderer is LineRenderer)
                return false;

            return true;
        }

        /// <summary>
        /// Tracks the remote aircraft's position relative to the active camera at render
        /// rate. The player perceives motion relative to the camera — which TCA moves on
        /// the physics timeline — so fore/aft sign flips of this relative motion ARE the
        /// jitter the player sees, regardless of how smooth world-space motion is.
        /// </summary>
        private void TrackCameraRelativeMotion()
        {
            var camera = Camera.main;
            if (camera == null)
            {
                _hasCameraRelativePosition = false;
                return;
            }

            Vector3 relative = transform.position - camera.transform.position;
            if (_hasCameraRelativePosition)
            {
                Vector3 delta = relative - _lastCameraRelativePosition;
                float step = delta.magnitude;
                if (step > _maxCameraRelativeStep)
                    _maxCameraRelativeStep = step;

                Vector3 axis = _lastSampleVelocity.sqrMagnitude > 0.01f
                    ? _lastSampleVelocity.normalized
                    : transform.forward;
                float along = Vector3.Dot(delta, axis);
                TrackVelocityAxisOscillation(along, ref _lastCameraRelativeAlongVelocity, ref _cameraRelativeSignFlips);
            }

            _lastCameraRelativePosition = relative;
            _hasCameraRelativePosition = true;
        }

        private void DiagnoseExternalTransformDrift()
        {
            if (!_hasAppliedPose || Time.time - _lastDriftDiagnosticTime < 1f)
                return;

            // The body is dynamic: after each pose write, physics integrates the applied
            // velocity for one step, so the transform is EXPECTED to sit ahead of the last
            // applied position by velocity * fixedDeltaTime. Only flag drift beyond that
            // (collision shoves, external movers) — small transients self-correct at the
            // next FixedUpdate anyway.
            Vector3 expectedPosition = _lastAppliedPosition + _lastSampleVelocity * Time.fixedDeltaTime;
            float drift = Vector3.Distance(transform.position, expectedPosition);
            float angleDrift = Quaternion.Angle(transform.rotation, _lastAppliedRotation);
            if (drift > 2f || angleDrift > 10f)
            {
                _lastDriftDiagnosticTime = Time.time;
                Log.Warning(Tag, $"External transform drift before LateUpdate: pos={drift:F3}m rot={angleDrift:F2}deg " +
                                 $"current={transform.position} expected={expectedPosition}");
            }
        }

        private static Quaternion NormalizeRotation(Quaternion rotation)
        {
            float sqrMagnitude =
                rotation.x * rotation.x +
                rotation.y * rotation.y +
                rotation.z * rotation.z +
                rotation.w * rotation.w;
            if (sqrMagnitude < 0.000001f)
                return Quaternion.identity;

            if (Mathf.Abs(1f - sqrMagnitude) > 0.0001f)
            {
                float invMagnitude = 1f / Mathf.Sqrt(sqrMagnitude);
                rotation.x *= invMagnitude;
                rotation.y *= invMagnitude;
                rotation.z *= invMagnitude;
                rotation.w *= invMagnitude;
            }

            return rotation;
        }

        private void ApplyFlags(byte flags)
        {
            // Bit 0:Afterburner 1:GearDown 2:FlapsDown 3:IsFiring 4:Flare 5:Chaff 6:NavMode 7:WoW
            bool ab = (flags & (1 << 0)) != 0 && HasAfterburner();
            bool gearDown  = (flags & (1 << 1)) != 0;
            _flapsDown     = (flags & (1 << 2)) != 0;
            _isFiring      = (flags & (1 << 3)) != 0;
            _isFlareFiring = (flags & (1 << 4)) != 0;
            _isChaffFiring = (flags & (1 << 5)) != 0;
            bool navMode   = (flags & (1 << 6)) != 0;
            _isWeightOnWheels = (flags & (1 << 7)) != 0;

            if (ab != _afterburnerActive) { _afterburnerActive = ab; SetAfterburnerState(ab); }

            // Formation lights follow nav mode natively (FireControl.OnNavMode →
            // SetLightsOn), but a clone never changes mode so its lights stayed
            // stuck on. Mirror the owner's synced nav-mode state instead.
            if (navMode != _lightsOn)
            {
                _lightsOn = navMode;
                try { _aircraft?.SetLightsOn(navMode); }
                catch { }
            }

            // First flags packet: adopt the gear state directly — it's the initial
            // state, not a change, and must not be debounced (or the clone would
            // briefly snap to the wrong default at spawn).
            if (!_hasReceivedGearFlag)
            {
                _hasReceivedGearFlag = true;
                _gearDown = gearDown;
                _pendingGearDown = gearDown;
            }
            // Debounce subsequent gear changes: only commit after the incoming flag has
            // held the new value for a short window. Real gear changes are slow (3s
            // animation), so this is imperceptible — but it filters transient flag
            // corruption (e.g. packets whose flag byte was left at default by a failed
            // sender read), which otherwise makes the clone's gear cycle on its own.
            else if (gearDown != _pendingGearDown)
            {
                _pendingGearDown = gearDown;
                _pendingGearDownSince = Time.time;
            }
            else if (_pendingGearDown != _gearDown
                && Time.time - _pendingGearDownSince >= GearDebounceSeconds)
            {
                bool previous = _gearDown;
                _gearDown = _pendingGearDown;
                Log.Info(Tag, $"Synced gear flag changed {previous} -> {_gearDown}");
            }

            ReconcileGearState();
        }

        /// <summary>
        /// Continuously reconciles the native gear state with the synced flag.
        /// Edge-triggering alone is unsafe: LandingGear.SetGearLowered silently ignores
        /// requests while weight-on-wheels, which would permanently eat an edge-triggered
        /// command. Reconciling every frame retries until the native state matches.
        /// </summary>
        private void ReconcileGearState()
        {
            var gear = _aircraft != null ? _aircraft.LandingGear : null;
            if (gear == null)
                return;

            if (gear.IsGearLowered == _gearDown)
            {
                _hasAppliedGearState = true;
                return;
            }

            try
            {
                if (!_hasAppliedGearState)
                {
                    // First application snaps to the synced state — an airborne clone
                    // shouldn't spawn gear-down and slowly retract.
                    gear.ForceGearLowered(_gearDown);
                }
                else
                {
                    // Animated change via the native path (FreeWheel lerps retractPercent
                    // and drives the gear Animator). Ignored while WoW; retried next frame.
                    gear.SetGearLowered(_gearDown);
                }
                _hasAppliedGearState = true;
                LogGearDiagnostics($"apply gearDown={_gearDown}");
            }
            catch (Exception ex)
            {
                if (Time.time - _lastGearErrorTime > 30f)
                {
                    _lastGearErrorTime = Time.time;
                    Log.Warning(Tag, $"Gear reconcile failed: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Dumps the full gear animation chain state (motion-debug only). Identifies
        /// exactly where gear animation breaks: wheel enabled state, useAnimation flag,
        /// retract progress, and Animator/controller wiring.
        /// </summary>
        private void LogGearDiagnostics(string context)
        {
            if (!RemoteMotionDebug.Enabled)
                return;

            var gear = _aircraft != null ? _aircraft.LandingGear : null;
            if (gear == null)
            {
                Log.Info(Tag, $"[GEAR-DBG] {context}: no LandingGear");
                return;
            }

            var sb = new System.Text.StringBuilder(256);
            sb.Append($"[GEAR-DBG] {context}: lowered={gear.IsGearLowered} WoW={gear.IsWeightOnWheels} ")
              .Append($"avgState={gear.GetAverageGearState():F2} moving={gear.IsGearMoving} synced={_gearDown}");

            foreach (var wheel in GetComponentsInChildren<Falcon.Vehicles.FreeWheel>(true))
            {
                if (wheel == null) continue;
                var animator = wheel.AircraftAnimator;
                string animatorState = animator == null ? "NULL"
                    : !animator.enabled ? "DISABLED"
                    : animator.runtimeAnimatorController == null ? "NO-CONTROLLER"
                    : animator.runtimeAnimatorController.name;
                sb.Append($" | {wheel.name}: en={wheel.enabled} useAnim={wheel.useAnimation} ")
                  .Append($"retract={wheel.RetractedState:F2} param={wheel.GearUpAnimationName} animator={animatorState}");
            }

            Log.Info(Tag, sb.ToString());
        }

        private void LogInterpolationDiagnostics(Vector3 localPos, InterpolationSample sample)
        {
            // Periodic gear-chain dump (motion-debug only, every 5s)
            if (RemoteMotionDebug.Enabled && Time.time - _lastGearDiagnosticTime > 5f)
            {
                _lastGearDiagnosticTime = Time.time;
                LogGearDiagnostics("periodic");
            }

            if (Time.time - _lastInterpDiagnosticTime < 5f)
                return;
            _lastInterpDiagnosticTime = Time.time;

            if (_buffer == null || !_buffer.TryGetSampleStats(out int count, out float remoteSpan, out float localSpan))
            {
                Log.Warning(Tag, "Interp diag: buffer empty");
                return;
            }

            float sampleRate = localSpan > 0.001f && count > 1 ? (count - 1) / localSpan : 0f;
            bool hasDetailed = _buffer.TryGetDetailedStats(out var stats);
            float newestAge = hasDetailed ? Time.time - stats.NewestLocalReceiveTime : 0f;
            float avgStep = _stepCount > 0 ? _stepSum / _stepCount : 0f;
            float avgExpectedStep = _stepCount > 0 ? _expectedStepSum / _stepCount : 0f;
            float avgJitterError = _stepCount > 0 ? _jitterErrorSum / _stepCount : 0f;
            float avgSmoothingCorrection = _stepCount > 0 ? _smoothingCorrectionSum / _stepCount : 0f;
            float avgAngleStep = _angleStepCount > 0 ? _angleStepSum / _angleStepCount : 0f;
            float extrapMs = _buffer.LastExtrapolationSeconds * 1000f;

            if (count < 3 || sampleRate < 45f || localSpan - remoteSpan > 0.25f
                || newestAge > 0.15f || _buffer.LastMode != InterpolationMode.Interpolate
                || _maxAppliedStep > _maxExpectedStep * 2f + 2f || _maxAppliedAngleStep > 10f
                || _maxJitterError > 3f || _maxRendererOffsetChange > 1f || _maxRendererSizeChange > 10f
                || _cameraRelativeSignFlips > 2)
            {
                Log.Warning(Tag, $"Motion diag: mode={_buffer.LastMode} count={count} recvHz={sampleRate:F1} " +
                                 $"remoteSpan={remoteSpan:F2}s localSpan={localSpan:F2}s newestAge={newestAge * 1000f:F0}ms " +
                                 $"renderLag={(stats.NewestRemoteTime - _buffer.LastRenderTime) * 1000f:F0}ms " +
                                 $"effDelay={_buffer.LastEffectiveInterpolationDelay * 1000f:F0}ms " +
                                 $"lead={_buffer.LastBufferedLeadSeconds * 1000f:F0}ms " +
                                 $"compLead={_buffer.LastLatencyCompensationSeconds * 1000f:F0}ms " +
                                 $"conf={_buffer.LastManeuverConfidence:F2} " +
                                 $"jitter={_buffer.LastEstimatedJitterSeconds * 1000f:F0}ms " +
                                 $"maxRemoteGap={stats.MaxRemoteGap * 1000f:F0}ms maxRecvGap={stats.MaxLocalGap * 1000f:F0}ms " +
                                 $"extrap={extrapMs:F0}ms avgStep={avgStep:F2}m maxStep={_maxAppliedStep:F2}m " +
                                 $"avgExpected={avgExpectedStep:F2}m maxExpected={_maxExpectedStep:F2}m " +
                                 $"avgJitterErr={avgJitterError:F2}m maxJitterErr={_maxJitterError:F2}m " +
                                 $"maxAlongErr={_maxAlongVelocityError:F2}m maxLatErr={_maxLateralError:F2}m " +
                                 $"avgSmoothCorr={avgSmoothingCorrection:F2}m maxSmoothCorr={_maxSmoothingCorrection:F2}m " +
                                 $"clockErr={_buffer.LastRenderClockError * 1000f:F0}ms clockCorr={_buffer.LastRenderClockCorrection * 1000f:F1}ms " +
                                 $"clockRate={_buffer.LastRenderClockRate:F3} " +
                                 $"clockLarge={_buffer.LastRenderClockLargeError} clockClampBack={_buffer.LastRenderClockClampedBackward} " +
                                 $"droppedOld={_buffer.DroppedOutOfOrderSamples} droppedBad={_buffer.DroppedInvalidSamples} " +
                                 $"avgRot={avgAngleStep:F2}deg maxRot={_maxAppliedAngleStep:F2}deg " +
                                 $"maxRendererStep={_maxRendererStep:F2}m maxRendererOffset={_maxRendererOffsetChange:F2}m " +
                                 $"maxRendererSize={_maxRendererSizeChange:F2}m " +
                                 $"camRelFlips={_cameraRelativeSignFlips} maxCamRelStep={_maxCameraRelativeStep:F2}m " +
                                 $"pos={localPos} remoteTime={sample.RemoteTimestamp:F2}");
            }

            _maxAppliedStep = 0f;
            _stepSum = 0f;
            _stepCount = 0;
            _maxExpectedStep = 0f;
            _expectedStepSum = 0f;
            _maxJitterError = 0f;
            _jitterErrorSum = 0f;
            _maxAlongVelocityError = 0f;
            _maxLateralError = 0f;
            _maxSmoothingCorrection = 0f;
            _smoothingCorrectionSum = 0f;
            _maxAppliedAngleStep = 0f;
            _angleStepSum = 0f;
            _angleStepCount = 0;
            _maxRendererStep = 0f;
            _maxRendererOffsetChange = 0f;
            _maxRendererSizeChange = 0f;
            _cameraRelativeSignFlips = 0;
            _maxCameraRelativeStep = 0f;
        }

        private void UpdateDebugDiagnostics(
            Vector3 prePosePosition,
            Quaternion prePoseRotation,
            Vector3 rbPositionBefore,
            Vector3 rbVelocityBefore,
            Vector3 rbAngularVelocityBefore,
            Vector3 previousAppliedPosition,
            bool hadAppliedPose,
            Vector3 appliedPosition,
            Quaternion appliedRotation,
            Vector3 smoothedPosition,
            InterpolationSample sample)
        {
            if (!RemoteMotionDebug.Enabled)
            {
                _debugVisualizer?.SetVisible(false);
                return;
            }

            var sampleVelocity = new Vector3(sample.VelX, sample.VelY, sample.VelZ);
            var velocityAxis = sampleVelocity.sqrMagnitude > 0.01f
                ? sampleVelocity.normalized
                : appliedRotation * Vector3.forward;

            Vector3 appliedStep = hadAppliedPose ? appliedPosition - previousAppliedPosition : Vector3.zero;
            Vector3 externalDrift = hadAppliedPose ? prePosePosition - previousAppliedPosition : Vector3.zero;
            float appliedAlongVelocity = Vector3.Dot(appliedStep, velocityAxis);
            float externalAlongVelocity = Vector3.Dot(externalDrift, velocityAxis);
            float externalLateral = (externalDrift - velocityAxis * externalAlongVelocity).magnitude;

            TrackVelocityAxisOscillation(appliedAlongVelocity, ref _lastAppliedStepAlongVelocity, ref _appliedVelocityAxisSignFlips);
            TrackVelocityAxisOscillation(externalAlongVelocity, ref _lastExternalDriftAlongVelocity, ref _externalVelocityAxisSignFlips);

            if (_debugVisualizer == null)
                _debugVisualizer = new RemoteMotionDebugVisualizer(name);

            _debugVisualizer.Update(
                appliedPosition,
                appliedRotation,
                previousAppliedPosition,
                prePosePosition,
                rbPositionBefore,
                _lastRendererCenter,
                sampleVelocity,
                hadAppliedPose,
                _hasRendererCenter,
                RemoteMotionDebug.DrawScale);

            if (Time.time - _lastDebugMotionLogTime < RemoteMotionDebug.LogIntervalSeconds)
                return;

            _lastDebugMotionLogTime = Time.time;

            int count = 0;
            float remoteSpan = 0f;
            float localSpan = 0f;
            _buffer?.TryGetSampleStats(out count, out remoteSpan, out localSpan);
            float rbPoseDrift = Vector3.Distance(rbPositionBefore, prePosePosition);
            float rotationDrift = Quaternion.Angle(prePoseRotation, _lastAppliedRotation);
            float visualCorrection = Vector3.Distance(appliedPosition, smoothedPosition);

            Log.Info(Tag,
                $"Motion debug: mode={_buffer?.LastMode.ToString() ?? "<none>"} count={count} " +
                $"remoteSpan={remoteSpan:F3}s localSpan={localSpan:F3}s " +
                $"preDrift={externalDrift.magnitude:F3}m alongVel={externalAlongVelocity:F3}m lateral={externalLateral:F3}m " +
                $"rotDrift={rotationDrift:F2}deg appliedStep={appliedStep.magnitude:F3}m appliedAlongVel={appliedAlongVelocity:F3}m " +
                $"expectedStep={sampleVelocity.magnitude * Time.deltaTime:F3}m visualCorrection={visualCorrection:F3}m " +
                $"clockErr={_buffer?.LastRenderClockError * 1000f ?? 0f:F0}ms clockCorr={_buffer?.LastRenderClockCorrection * 1000f ?? 0f:F1}ms " +
                $"clockRate={_buffer?.LastRenderClockRate ?? 1f:F3} " +
                $"vel={sampleVelocity.magnitude:F1}m/s rbVelBefore={rbVelocityBefore.magnitude:F1}m/s " +
                $"rbAngVelBefore={rbAngularVelocityBefore.magnitude:F2}rad/s rbPoseDrift={rbPoseDrift:F3}m " +
                $"rendererOffset={_lastRendererOffset.magnitude:F3}m rendererSize={_lastRendererSize} " +
                $"axisFlips=applied:{_appliedVelocityAxisSignFlips},external:{_externalVelocityAxisSignFlips} " +
                $"camRelFlips={_cameraRelativeSignFlips} maxCamRelStep={_maxCameraRelativeStep:F2}m " +
                $"root={appliedPosition} pre={prePosePosition}");

            _appliedVelocityAxisSignFlips = 0;
            _externalVelocityAxisSignFlips = 0;
        }

        private static void TrackVelocityAxisOscillation(float value, ref float previousValue, ref int signFlips)
        {
            if (Mathf.Abs(value) > 0.03f && Mathf.Abs(previousValue) > 0.03f
                && Mathf.Sign(value) != Mathf.Sign(previousValue))
            {
                signFlips++;
            }

            previousValue = value;
        }
        private void SetAfterburnerState(bool active)
        {
            // Visual engine state is applied once per frame after pose interpolation.
        }

        private void ApplyRemoteFlightControls()
        {
            if (_aircraft == null) return;

            var input = _aircraft.FlightControls;
            input.Throttle = _throttle;
            input.Afterburner = GetAfterburnerThrottle();
            input.NozzleAnalog = GetNozzleAnalog();
            input.AreFlapsRequested = _flapsDown;
            input.Brakes = _brakeState;
            input.IsEngineOn = true;
            _aircraft.FlightControls = input;
        }

        private void UpdateEngineThrottle()
        {
            float afterburnerThrottle = GetAfterburnerThrottle();

            if (_aircraft?.Engines != null)
            {
                ApplyRemoteFlightControls();
                foreach (var engine in _aircraft.Engines)
                {
                    try
                    {
                        if (engine == null) continue;
                        engine.SetEnabledForAllInstancesOfEngine(true);
                        engine.UpdateEngineSpooling(Time.deltaTime);
                        engine.UpdateThrottles(_throttle, afterburnerThrottle);
                        if (engine.VTOLNozzleMax > 0f)
                        {
                            engine.VTOLNozzleAngle = Mathf.Clamp(_nozzleAngle, 0f, engine.VTOLNozzleMax);
                            foreach (var part in engine.OwnedVTOLAnimatedParts)
                                part?.UpdateManually(-engine.VTOLNozzleAngle, Time.deltaTime);
                        }
                        engine.UpdateEngine(Time.deltaTime);
                        engine.SetIsPlayer(false);
                    }
                    catch { }
                }
            }

            foreach (var efx in _engineFXComponents)
            {
                if (efx == null) continue;
                try
                {
                    bool efxHasAfterburner = EngineFxHasAfterburner(efx);
                    float efxAfterburnerThrottle = efxHasAfterburner ? afterburnerThrottle : 0f;

                    if (!_startedEngineFX.Contains(efx))
                    {
                        efx.Startup();
                        if (efxHasAfterburner)
                        {
                            if (_efxConfigureAfterburnerFast != null)
                                _efxConfigureAfterburnerFast(efx);
                            else
                                _efxConfigureAfterburner?.Invoke(efx, null);
                        }
                        _startedEngineFX.Add(efx);
                    }
                    // Pre-boxed value: FieldInfo.SetValue with a cached box is
                    // allocation-free, and this write is always `true`.
                    _efxRunning?.SetValue(efx, BoxedTrue);
                    efx.SetThrottle(_throttle);
                    efx.SetAfterburner(efxAfterburnerThrottle);

                    if (_efxUpdateAfterburnerMeshFast != null)
                    {
                        _efxUpdateAfterburnerMeshFast(efx, efxAfterburnerThrottle);
                    }
                    else if (_efxUpdateAfterburnerMesh != null)
                    {
                        _efxFloatArg[0] = efxAfterburnerThrottle;
                        _efxUpdateAfterburnerMesh.Invoke(efx, _efxFloatArg);
                    }

                    if (_efxUpdateFast != null)
                        _efxUpdateFast(efx);
                    else
                        _efxUpdate?.Invoke(efx, null);
                }
                catch { }
            }

            // UniAircraft.Update (which runs RunSensorsAndSignature) is disabled on
            // remote puppets, so mirror engine/afterburner/radar state onto Target.Signature
            // directly. Otherwise IR missile lock distance and flare saturation contrast
            // see stale default throttle=0 / afterburner=false / radar=false values.
            var signature = _aircraft?.Target?.Signature;
            if (signature != null)
            {
                bool alive = _aircraft.Damage == null || !_aircraft.Damage.IsDestroyed;
                signature.IsEngineRunning = alive;
                signature.EngineThrottle = alive ? Mathf.Clamp01(_throttle) : 0f;
                signature.IsEngineAfterburning = alive && afterburnerThrottle > 0.1f;
                signature.IsRadarEmitting = alive && (_aircraft.Radar?.IsActive ?? false);
            }
        }

        private bool HasAfterburner()
        {
            if (_aircraft?.Engines == null) return false;
            foreach (var engine in _aircraft.Engines)
                if (engine != null && engine.HasAfterburner)
                    return true;
            return false;
        }

        private float GetAfterburnerThrottle()
        {
            return _afterburnerActive && HasAfterburner() ? 1f : 0f;
        }

        private float GetNozzleAnalog()
        {
            float maxNozzleAngle = GetMaxNozzleAngle();
            return maxNozzleAngle > 0.01f
                ? Mathf.Clamp01(_nozzleAngle / maxNozzleAngle)
                : 0f;
        }

        private float GetMaxNozzleAngle()
        {
            if (_aircraft?.Engines == null) return 0f;

            float max = 0f;
            foreach (var engine in _aircraft.Engines)
                if (engine != null && engine.VTOLNozzleMax > max)
                    max = engine.VTOLNozzleMax;
            return max;
        }

        private static bool EngineFxHasAfterburner(EngineFX efx)
        {
            if (efx == null)
                return false;

            // Compiled field getter: no boxed bool per read. Read every frame (not
            // cached per component) because InitializeWithData can rewrite the field.
            if (_efxGetHasAfterburnerFast != null)
            {
                try { return _efxGetHasAfterburnerFast(efx); }
                catch { return false; }
            }

            if (_efxHasAfterburner == null)
                return false;

            try { return Convert.ToBoolean(_efxHasAfterburner.GetValue(efx)); }
            catch { return false; }
        }

        private float GetFlapAngle()
        {
            if (_lastFlapUpdateFrame == Time.frameCount)
            {
                if (_aircraft?.Flaps != null)
                    _aircraft.Flaps.Angle = _flapAngle;
                return _flapAngle;
            }

            _lastFlapUpdateFrame = Time.frameCount;

            try
            {
                if (_aircraft?.Flaps != null)
                {
                    _aircraft.Flaps.Update(_speedKIAS, _nozzleAngle, _flapsDown, Time.deltaTime);
                    _flapAngle = _aircraft.Flaps.Angle;
                    return _flapAngle;
                }
            }
            catch { }

            _flapAngle = _flapsDown ? 25f : 0f;
            return _flapAngle;
        }

        private void UpdateControlSurfaces()
        {
            if (_animatedParts.Count > 0)
            {
                // FlightInput is a plain public struct — write it directly instead
                // of the old reflection dummy (8 boxed SetValue calls per frame).
                // Same values assigned in the same order as before.
                _partsFlightInput.Pitch = _pitch;
                _partsFlightInput.Roll = _roll;
                _partsFlightInput.Yaw = _yaw;
                _partsFlightInput.NozzleAnalog = GetNozzleAnalog();
                _partsFlightInput.Throttle = _throttle;
                _partsFlightInput.Afterburner = GetAfterburnerThrottle();
                _partsFlightInput.Brakes = _brakeState;
                _partsFlightInput.AreFlapsRequested = _flapsDown;

                float flapAngle = GetFlapAngle();
                float deltaTime = Time.deltaTime;
                foreach (var part in _animatedParts)
                {
                    try
                    {
                        part?.UpdateAutomatic(_partsFlightInput, flapAngle, _speedKIAS,
                            _brakeState, _isWeightOnWheels, deltaTime);
                    }
                    catch { }
                }
            }

            _swingWings?.UpdateAutoSpeed(Time.deltaTime, _speedKIAS);

            // Clone engines are always running, so spin props/rotors continuously
            // (native gates on the main engine, which UniAircraft.Update would do)
            for (int i = 0; i < _spinningParts.Count; i++)
            {
                var part = _spinningParts[i];
                if (part != null && part.Part != null)
                    part.Spin(Time.deltaTime);
            }
        }

        private void UpdateGunFireEffects()
        {
            if (_isFiring && !_wasFiringPrevFrame)
                foreach (var ps in _muzzleFlashSystems) { if (ps != null && !ps.isPlaying) ps.Play(); }
            else if (!_isFiring && _wasFiringPrevFrame)
                foreach (var ps in _muzzleFlashSystems) { if (ps != null && ps.isPlaying) ps.Stop(); }
            _wasFiringPrevFrame = _isFiring;
        }

        private void UpdateCountermeasures()
        {
            if (WorldCountermeasures) return;
            if (!_cmInitialized)
                InitializeCountermeasures();
            if (_countermeasures == null) return;

            // Edge-triggered: log rising edge for debugging.
            // The continuous flag is set every frame below because
            // UniAircraft.FixedUpdate() clears it via IsPilotBypassed → ResetControls.
            if (_isFlareFiring && !_wasFlareFiringPrevFrame)
                Log.Debug(Tag, "Flare firing started (rising edge)");
            if (_isChaffFiring && !_wasChaffFiringPrevFrame)
                Log.Debug(Tag, "Chaff firing started (rising edge)");

            // Set continuous launching flags directly on CountermeasureLauncher.
            // Must re-set every frame because UniAircraft.FixedUpdate() clears them
            // via IsPilotBypassed → ResetControls → WeaponControls.Reset() → lines
            // 354-355 copy zeroed values to CountermeasureLauncher before its CM.Update().
            _countermeasures.IsFlareContinouslyLaunching = _isFlareFiring;
            _countermeasures.IsChaffContinouslyLaunching = _isChaffFiring;

            // Drive CM processing ourselves — the FixedUpdate CM.Update() runs
            // with cleared flags (no-op), so we call it here with correct flags.
            // CountermeasureLauncher.Update() is time-gated via FireDelay, safe to
            // call multiple times per frame.
            if (_isFlareFiring || _isChaffFiring)
                _countermeasures.Update();

            _wasFlareFiringPrevFrame = _isFlareFiring;
            _wasChaffFiringPrevFrame = _isChaffFiring;
        }

        private void InitializeCountermeasures()
        {
            _cmInitialized = true;
            var ac = GetComponentInParent<UniAircraft>() ?? GetComponentInChildren<UniAircraft>(true);
            if (ac == null) return;

            // Direct API access — CountermeasureLauncher and its fields are public.
            // No reflection needed.
            _countermeasures = ac.Countermeasures;
        }

        private void InitializeReflection()
        {
            if (_reflectionInitialized) return;
            _reflectionInitialized = true;

            BuildEngineFxAccessors();

            _animPartType = Type.GetType("Falcon.UniversalAircraft.UniAnimatedPart, Assembly-CSharp");

            Log.Debug(Tag, $"Reflection: EFXfast update={_efxUpdateFast != null} " +
                $"mesh={_efxUpdateAfterburnerMeshFast != null} hasAB={_efxGetHasAfterburnerFast != null} " +
                $"Anim={_animPartType != null}");
        }

        /// <summary>
        /// Builds the static EngineFX private-member accessors once per process.
        /// They are bound to the EngineFX type only (open-instance delegates), never
        /// to a component instance, so they cannot go stale across respawns or
        /// component changes; per-instance state (_engineFXComponents,
        /// _startedEngineFX) is rebuilt in Initialize() on every spawn. Any failure
        /// leaves the corresponding *Fast delegate null and the code falls back to
        /// the original MethodInfo/FieldInfo reflection path.
        /// </summary>
        private static void BuildEngineFxAccessors()
        {
            if (_efxAccessorsBuilt) return;
            _efxAccessorsBuilt = true;

            var f = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var t = typeof(EngineFX);
            _efxRunning = t.GetField("isRunning", f);
            _efxHasAfterburner = t.GetField("hasAfterburner", f);
            _efxConfigureAfterburner = t.GetMethod("ConfigureAfterburner", f);
            _efxUpdateAfterburnerMesh = t.GetMethod("UpdateAfterburnerMesh", f);
            _efxUpdate = t.GetMethod("Update", f);

            // Open-instance delegates for the private per-frame methods: no
            // object[] argument array and no boxing per call.
            try
            {
                if (_efxUpdate != null)
                    _efxUpdateFast = (Action<EngineFX>)Delegate.CreateDelegate(
                        typeof(Action<EngineFX>), _efxUpdate);
            }
            catch (Exception ex) { Log.Warning(Tag, $"EngineFX Update delegate failed: {ex.Message}"); }

            try
            {
                if (_efxConfigureAfterburner != null)
                    _efxConfigureAfterburnerFast = (Action<EngineFX>)Delegate.CreateDelegate(
                        typeof(Action<EngineFX>), _efxConfigureAfterburner);
            }
            catch (Exception ex) { Log.Warning(Tag, $"EngineFX ConfigureAfterburner delegate failed: {ex.Message}"); }

            try
            {
                if (_efxUpdateAfterburnerMesh != null)
                    _efxUpdateAfterburnerMeshFast = (Action<EngineFX, float>)Delegate.CreateDelegate(
                        typeof(Action<EngineFX, float>), _efxUpdateAfterburnerMesh);
            }
            catch (Exception ex) { Log.Warning(Tag, $"EngineFX UpdateAfterburnerMesh delegate failed: {ex.Message}"); }

            // Compiled getter for the private hasAfterburner field (avoids a boxed
            // bool per component per frame from FieldInfo.GetValue).
            try
            {
                if (_efxHasAfterburner != null)
                {
                    var efx = Expression.Parameter(typeof(EngineFX), "efx");
                    _efxGetHasAfterburnerFast = Expression.Lambda<Func<EngineFX, bool>>(
                        Expression.Field(efx, _efxHasAfterburner), efx).Compile();
                }
            }
            catch (Exception ex) { Log.Warning(Tag, $"EngineFX hasAfterburner getter failed: {ex.Message}"); }
        }

        private void FindEngineFXComponents()
        {
            // EngineFX is a compile-time type; the generic overload matches the old
            // IsAssignableFrom scan (derived components included).
            GetComponentsInChildren(true, _engineFXComponents);
            Log.Debug(Tag, $"Found {_engineFXComponents.Count} EngineFX");
        }

        private void FindMuzzleFlashSystems()
        {
            foreach (var ps in GetComponentsInChildren<ParticleSystem>(true))
            {
                string n = ps.gameObject.name.ToLower();
                string p = ps.transform.parent?.name.ToLower() ?? "";
                if (n.Contains("muzzle") || n.Contains("flash") ||
                    p.Contains("gun") || p.Contains("barrel") || p.Contains("firepoint"))
                    _muzzleFlashSystems.Add(ps);
            }
            Log.Debug(Tag, $"Found {_muzzleFlashSystems.Count} muzzle flash systems");
        }

        private Dictionary<string, Transform> BuildTransformDict()
        {
            var dict = new Dictionary<string, Transform>();
            foreach (var t in GetComponentsInChildren<Transform>(true))
                if (!dict.ContainsKey(t.name)) dict[t.name] = t;
            return dict;
        }

        private void FindNativeAnimationComponents()
        {
            var f = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            // Landing gear is accessed via the direct UniAircraft.LandingGear API
            // (see ReconcileGearState) — no reflection needed.

            // UniAnimatedPart — build from UniAircraftData (UniAircraft.Start() hasn't run)
            object data = null;
            Component parentAc = null;
            Dictionary<string, Transform> tDict = null;

            if (_animPartType != null)
            {
                var dataType = Type.GetType("Falcon.UniversalAircraft.UniAircraftData, Assembly-CSharp");
                var propType = Type.GetType("Falcon.UniversalAircraft.AnimatedPartProperties, Assembly-CSharp");
                if (dataType != null && propType != null)
                {
                    var dataField = typeof(UniAircraft).GetField("Data", f);
                    var partsField = dataType.GetField("AnimatedParts", BindingFlags.Public | BindingFlags.Instance);
                    var partRefField = propType.GetField("Part", BindingFlags.Public | BindingFlags.Instance);

                    parentAc = GetComponentInParent(typeof(UniAircraft));
                    if (parentAc != null) data = dataField?.GetValue(parentAc);
                    var parts = data != null ? partsField?.GetValue(data) as System.Collections.IList : null;

                    if (parts != null)
                    {
                        tDict = BuildTransformDict();
                        foreach (var pd in parts)
                        {
                            if (pd == null) continue;
                            string tn = partRefField?.GetValue(pd)?.ToString() ?? "";
                            if (tDict.TryGetValue(tn, out Transform pt))
                            {
                                try
                                {
                                    // _animPartType always resolves to the referenced
                                    // Assembly-CSharp type, so the cast is a formality
                                    // that lets the hot path call UpdateAutomatic
                                    // directly instead of via MethodInfo.Invoke.
                                    if (Activator.CreateInstance(_animPartType, pd, pt) is UniAnimatedPart typedPart)
                                        _animatedParts.Add(typedPart);
                                }
                                catch { }
                            }
                        }
                    }
                }
            }

            // SwingWings — direct API. (The old reflection lookup used
            // GetField("HasSwingWings"), but that's a property, so it always
            // returned null and swing wings silently never initialized.)
            var ac = _aircraft != null ? _aircraft : GetComponentInParent<UniAircraft>();
            var swProps = ac != null && ac.Data != null ? ac.Data.SwingWings : null;
            if (swProps != null && swProps.HasSwingWings)
            {
                try
                {
                    if (tDict == null) tDict = BuildTransformDict();
                    var sw = new SwingWings();
                    sw.InitializeWithData(swProps, tDict);
                    _swingWings = sw;
                }
                catch (Exception ex)
                {
                    _swingWings = null;
                    Log.Warning(Tag, $"SwingWings init: {ex.Message}");
                }
            }

            // Spinners (props/rotors) — UniAircraft.Update normally drives these,
            // but it's disabled on clones, so rebuild and spin them ourselves.
            var spinners = ac != null && ac.Data != null ? ac.Data.Spinners : null;
            if (spinners != null && spinners.Count > 0)
            {
                if (tDict == null) tDict = BuildTransformDict();
                foreach (var spinner in spinners)
                {
                    if (spinner == null || string.IsNullOrEmpty(spinner.PartName)) continue;
                    if (tDict.TryGetValue(spinner.PartName, out var part) && part != null)
                        _spinningParts.Add(new Falcon.Vehicles.SpinningPart(part, spinner.SpinSpeedVector));
                }
            }

            Log.Info(Tag, $"Anim: {_animatedParts.Count} parts, Gear={_aircraft?.LandingGear != null}, " +
                          $"SW={_swingWings != null}, Spinners={_spinningParts.Count}");
        }

        private void LogVisualDiagnostics()
        {
            string parentName = transform.parent != null ? transform.parent.name : "<none>";
            string rootName = transform.root != null ? transform.root.name : "<none>";
            int enabledBehaviours = 0;
            var behaviourNames = "";
            foreach (var behaviour in GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (behaviour == null || !behaviour.enabled)
                    continue;

                enabledBehaviours++;
                if (enabledBehaviours <= 18)
                {
                    if (behaviourNames.Length > 0)
                        behaviourNames += ",";
                    behaviourNames += behaviour.GetType().Name;
                }
            }

            Log.Info(Tag, $"Visual diag init: object={name}, parent={parentName}, sceneRoot={rootName}, " +
                          $"isSceneRoot={transform.root == transform}, renderers={_renderers?.Length ?? 0}, " +
                          $"engineFX={_engineFXComponents.Count}, animParts={_animatedParts.Count}, " +
                          $"enabledBehaviours={enabledBehaviours} [{behaviourNames}]");
        }

        private void OnDestroy()
        {
            if (_originService != null)
                _originService.OriginShifted -= HandleOriginShift;

            _countermeasures = null;
            _swingWings = null;
            _spinningParts.Clear();
            _animatedParts.Clear();
            _engineFXComponents.Clear();
            _startedEngineFX.Clear();
            _muzzleFlashSystems.Clear();
            _debugVisualizer?.Dispose();
            _debugVisualizer = null;
        }
    }
}
