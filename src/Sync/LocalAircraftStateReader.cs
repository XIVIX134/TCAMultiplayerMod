using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using UnityEngine;
using Falcon.UniversalAircraft;
using Falcon.Weapons;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.Sync
{
    /// <summary>
    /// Reads the local player's aircraft state and produces an <see cref="AircraftStatePacket"/>.
    /// Uses direct API access where compile-time verified; minimal reflection otherwise.
    ///
    /// Reflection budget: ~15 member reads per frame typical, ~22 worst case. Target ≤25.
    /// Legacy FlightGamePatches used 148 reflection calls — this is a 6-10× reduction.
    /// PERF (Phase 2.2): all float member reads go through compiled Func&lt;object,float&gt;
    /// getters (see CreateFloatGetter) — no GetValue boxing on the hot path; only the
    /// boolean/sub-object reads still use raw reflection.
    ///
    /// Direct API (no reflection):
    ///   transform.position/rotation, Rigidbody.velocity/angularVelocity,
    ///   UniAircraft.Engines, .Flaps.AreFlapsDown, .UniPilot, .Fuel,
    ///   .Countermeasures, .FlightDamage, .Radar, Gun2.IsFiring
    ///
    /// Reflection required (~15-22 calls/frame):
    ///   FlightInput pitch/roll/yaw/throttle/afterburner, StickAndRudder fallback,
    ///   Engine throttle/afterburner fields, LandingGear, FlightStats,
    ///   BrakeState, WeaponControls (flare/chaff), FireControl.IsNavMode, NozzleAngle
    /// </summary>
    public class LocalAircraftStateReader
    {
        private readonly FloatingOriginService _originService;
        private uint _sequenceNumber;
        private bool _reflectionInitialized;

        // ── Cached reflection: FlightInput for stick positions ──────────────────
        // REFLECTION REQUIRED: FlightControls/FlightInput are internal fields on UniAircraft/UniPilot
        private FieldInfo _flightControlsField;
        private FieldInfo _flightInputField;
        private Func<object, bool> _getIsAfterburning;
        private object _frameFlightInput;

        // REFLECTION REQUIRED: StickAndRudder sub-object for raw input fallback
        private FieldInfo _stickAndRudderField;

        // PERF (Phase 2.2): compiled Func<object,float> getters replace the
        // Convert.ToSingle(member.GetValue(...)) reads on the send-rate hot path
        // (~15-22 boxed reads per ReadState ≈ 1,000+ boxes/s at 60 Hz → ~0).
        // Each getter is compiled from the resolved MemberInfo METADATA ONLY
        // (cast to member.DeclaringType, instance passed per call) — it is never
        // bound to an object instance, and is (re)built inside InitializeReflection
        // at exactly the points where the raw MemberInfo caches used to be
        // assigned, so aircraft-change invalidation semantics are unchanged.
        // A null getter means the member wasn't found — read skipped, exactly
        // like the old "if (memberInfo != null)" gates.
        private Func<object, float> _getInputThrottle;      // FlightInput.Throttle (field)
        private Func<object, float> _getInputAfterburner;   // FlightInput.Afterburner (field)
        private Func<object, float> _getPitch;              // FlightInput pitch (prop-else-field)
        private Func<object, float> _getRoll;               // FlightInput roll (prop-else-field)
        private Func<object, float> _getYaw;                // FlightInput yaw/rudder (prop-else-field)
        private Func<object, float> _getSarPitch;           // StickAndRudder pitch (prop-else-field)
        private Func<object, float> _getSarRoll;            // StickAndRudder roll (prop-else-field)
        private Func<object, float> _getSarYaw;             // StickAndRudder yaw (prop-else-field)
        private Func<object, float> _getEngineThrottle;     // UniEngine.Throttle (field)
        private Func<object, float> _getEngineAfterburner;  // UniEngine.Afterburner (field)
        private Func<object, float> _getSpeedKIAS;          // FlightStats.IndicatedAirspeedKnots (prop-else-field)
        private Func<object, float> _getBrakeState;         // UniAircraft.BrakeState (prop-else-field)

        // REFLECTION REQUIRED: LandingGear is not in the verified public API
        private FieldInfo _landingGearField;
        private PropertyInfo _landingGearProp;
        private Func<object, bool> _getGearIsDown;
        private Func<object, bool> _getWeightOnWheels;

        // REFLECTION REQUIRED: FlightStats not compile-time verified
        private PropertyInfo _flightStatsProp;
        private FieldInfo _flightStatsField;

        // REFLECTION REQUIRED: WeaponControls for flare/chaff firing state
        private FieldInfo _weaponControlsField;
        private Func<object, bool> _getIsFlareFiring;
        private Func<object, bool> _getIsChaffFiring;

        // REFLECTION REQUIRED: FireControl.IsNavMode not compile-time verified
        private FieldInfo _fireControlField;
        private Func<object, bool> _getIsNavMode;

        // Cached sub-object references (refreshed when the aircraft instance changes)
        private object _cachedFlightInput;
        private object _cachedLandingGear;
        private object _cachedFlightStats;
        private Gun2 _cachedGun;
        // DIRECT API: cached to avoid GetComponent<Rigidbody>() on every ReadState call
        // (send-rate hot path, e.g. 128Hz). Invalidated on aircraft instance change.
        private Rigidbody _cachedRigidbody;
        private int _cachedAircraftInstanceId;

        // PERF: StateReader delegates hoisted to fields — a method-group conversion
        // in the TryRead(...) call sites would allocate a fresh delegate per call
        // (5 allocs per ReadState = ~300/s at 60 Hz). Created once per instance.
        private readonly StateReader _readThrottleAndAfterburner;
        private readonly StateReader _readControlInputs;
        private readonly StateReader _readSpeedAndBrake;
        private readonly StateReader _readNozzleAngle;
        private readonly StateReader _readFlags;

        public LocalAircraftStateReader(FloatingOriginService originService)
        {
            _originService = originService ?? throw new ArgumentNullException(nameof(originService));

            _readThrottleAndAfterburner = ReadThrottleAndAfterburner;
            _readControlInputs = ReadControlInputs;
            _readSpeedAndBrake = ReadSpeedAndBrake;
            _readNozzleAngle = ReadNozzleAngle;
            _readFlags = ReadFlags;
        }

        public AircraftStatePacket ReadState(UniAircraft aircraft, ulong localPeerId, float timestamp)
        {
            // Auto-reset cached component references when the aircraft instance changes
            // (death + respawn creates a brand-new aircraft). Stale caches silently read
            // frozen state from the destroyed plane — remote players would see this
            // player's gear/flaps/speed locked at their pre-death values forever.
            int instanceId = aircraft.GetInstanceID();
            if (_reflectionInitialized && instanceId != _cachedAircraftInstanceId)
            {
                Log.Info("STATE-READ", "Aircraft instance changed (respawn) — refreshing reflection caches");
                ResetForNewAircraft();
            }

            if (!_reflectionInitialized)
            {
                InitializeReflection(aircraft);
                _cachedAircraftInstanceId = instanceId;
            }

            // Use the cached Rigidbody; refetch if missing/destroyed (Unity's overloaded
            // == treats a destroyed component as null, so this also self-heals).
            var rb = _cachedRigidbody;
            if (rb == null)
            {
                rb = aircraft.GetComponent<Rigidbody>();
                _cachedRigidbody = rb;
            }

            var packet = new AircraftStatePacket();
            packet.PlayerId = localPeerId;
            packet.AircraftType = aircraft.Data?.Name ?? "";
            packet.SequenceNumber = _sequenceNumber++;
            packet.Timestamp = timestamp;

            // ── Position (absolute via FloatingOriginService) ── DIRECT API
            Vector3 localPosition = rb != null ? rb.position : aircraft.transform.position;
            _originService.LocalToAbsolute(localPosition,
                out packet.PosX, out packet.PosY, out packet.PosZ);

            // ── Rotation ── DIRECT API
            var rot = rb != null ? rb.rotation : aircraft.transform.rotation;
            packet.RotX = rot.x;
            packet.RotY = rot.y;
            packet.RotZ = rot.z;
            packet.RotW = rot.w;

            // ── Velocity ── DIRECT API
            if (rb != null)
            {
                var vel = rb.velocity;
                packet.VelX = vel.x;
                packet.VelY = vel.y;
                packet.VelZ = vel.z;
                var angVel = rb.angularVelocity;
                packet.AngVelX = angVel.x;
                packet.AngVelY = angVel.y;
                packet.AngVelZ = angVel.z;
            }

            // ── Reflection-based reads ──
            // Each reader is isolated: one intermittently-failing read must NEVER blank
            // out the others. (A shared try/catch here once caused remote landing gear to
            // oscillate: any throw before ReadFlags left the flags byte at its default 0
            // = "gear up", so packets alternated between real and default flag values.)
            // Read live FlightInput once per tick (avoids double boxing the FlightInput struct).
            _frameFlightInput = null;
            TryRead(_readThrottleAndAfterburner, aircraft, ref packet, "throttle");
            TryRead(_readControlInputs, aircraft, ref packet, "controls");
            _frameFlightInput = null;
            TryRead(_readSpeedAndBrake, aircraft, ref packet, "speed");
            TryRead(_readNozzleAngle, aircraft, ref packet, "nozzle");
            TryRead(_readFlags, aircraft, ref packet, "flags");

            return packet;
        }

        /// <summary>Reset reflection state when aircraft changes (respawn/switch).</summary>
        public void ResetForNewAircraft()
        {
            _reflectionInitialized = false;
            _cachedFlightInput = null;
            _frameFlightInput = null;
            _cachedLandingGear = null;
            _cachedFlightStats = null;
            _cachedGun = null;
            _cachedRigidbody = null;
        }

        private delegate void StateReader(UniAircraft aircraft, ref AircraftStatePacket packet);

        private float _lastReadErrorLogTime;

        /// <summary>
        /// Runs one state reader in isolation so a failure can't prevent later readers
        /// from filling their part of the packet. Failures are logged (throttled) —
        /// silent failures here are how sync bugs hide.
        /// </summary>
        private void TryRead(StateReader reader, UniAircraft aircraft, ref AircraftStatePacket packet, string name)
        {
            try
            {
                reader(aircraft, ref packet);
            }
            catch (Exception ex)
            {
                if (Time.time - _lastReadErrorLogTime > 10f)
                {
                    _lastReadErrorLogTime = Time.time;
                    var inner = ex is TargetInvocationException tie && tie.InnerException != null
                        ? tie.InnerException
                        : ex;
                    Log.Warning("STATE-READ", $"Reader '{name}' failed: {inner.GetType().Name}: {inner.Message}");
                }
            }
        }

        // ════════════════════════════════════════════════════════════════
        //  Per-frame state reading
        // ════════════════════════════════════════════════════════════════

        private void ReadThrottleAndAfterburner(UniAircraft aircraft, ref AircraftStatePacket packet)
        {
            bool hasAfterburner = HasAfterburner(aircraft);

            // Try FlightInput first — primary source for player input
            var flightInput = _frameFlightInput ?? (_frameFlightInput = GetLiveFlightInput(aircraft));
            if (flightInput != null)
            {
                // REFLECTION REQUIRED: FlightInput.Throttle is not compile-time accessible
                // (compiled getter — no boxing)
                if (_getInputThrottle != null)
                    packet.Throttle = _getInputThrottle(flightInput);

                if (hasAfterburner)
                {
                    if (_getIsAfterburning != null)
                        packet.Afterburner = _getIsAfterburning(flightInput);

                    if (!packet.Afterburner && _getInputAfterburner != null)
                        packet.Afterburner = _getInputAfterburner(flightInput) > 0f;
                }
            }

            // Fallback: read from engine if FlightInput didn't provide values
            var engines = aircraft.Engines; // DIRECT API: UniAircraft.Engines is public
            if (engines != null && engines.Count > 0)
            {
                var engine = engines[0];
                if (engine != null)
                {
                    // REFLECTION REQUIRED: UniEngine.Throttle field not compile-time verified
                    // (compiled getter — no boxing)
                    if (packet.Throttle == 0f && _getEngineThrottle != null)
                        packet.Throttle = _getEngineThrottle(engine);

                    // REFLECTION REQUIRED: UniEngine.Afterburner field not compile-time verified
                    if (hasAfterburner && !packet.Afterburner && _getEngineAfterburner != null)
                    {
                        float abValue = _getEngineAfterburner(engine);
                        packet.Afterburner = abValue > 0.1f;
                    }
                }
            }

            if (!hasAfterburner)
                packet.Afterburner = false;
        }

        private void ReadControlInputs(UniAircraft aircraft, ref AircraftStatePacket packet)
        {
            // REFLECTION REQUIRED: FlightInput.Pitch/Roll/Yaw are private
            // (compiled getters — no boxing; prop-over-field priority baked in at init)
            var flightInput = _frameFlightInput ?? (_frameFlightInput = GetLiveFlightInput(aircraft));
            if (flightInput == null) return;

            if (_getPitch != null)
                packet.Pitch = _getPitch(flightInput);

            if (_getRoll != null)
                packet.Roll = _getRoll(flightInput);

            if (_getYaw != null)
                packet.Yaw = _getYaw(flightInput);

            // Fallback: StickAndRudder sub-object if primary inputs all zero
            if (packet.Pitch == 0f && packet.Roll == 0f && packet.Yaw == 0f
                && _stickAndRudderField != null)
            {
                // REFLECTION REQUIRED: StickAndRudder is a private sub-object on FlightInput
                var sar = _stickAndRudderField.GetValue(flightInput);
                if (sar != null)
                {
                    if (_getSarPitch != null)
                        packet.Pitch = _getSarPitch(sar);

                    if (_getSarRoll != null)
                        packet.Roll = _getSarRoll(sar);

                    if (_getSarYaw != null)
                        packet.Yaw = _getSarYaw(sar);
                }
            }
        }

        private void ReadSpeedAndBrake(UniAircraft aircraft, ref AircraftStatePacket packet)
        {
            // REFLECTION REQUIRED: FlightStats.IndicatedAirspeedKnots not compile-time verified
            // (compiled getter — no boxing)
            if (_cachedFlightStats != null && _getSpeedKIAS != null)
                packet.SpeedKIAS = _getSpeedKIAS(_cachedFlightStats);

            // REFLECTION REQUIRED: BrakeState accessibility unknown
            if (_getBrakeState != null)
                packet.BrakeState = _getBrakeState(aircraft);
        }

        private void ReadNozzleAngle(UniAircraft aircraft, ref AircraftStatePacket packet)
        {
            float maxNozzleAngle = GetMaxNozzleAngle(aircraft);
            if (maxNozzleAngle <= 0.01f)
            {
                packet.NozzleAngle = 0f;
                return;
            }

            // DIRECT API: UniAircraft reports the current smoothed VTOL angle.
            packet.NozzleAngle = Mathf.Clamp(aircraft.GetTrueNozzleAngle(), 0f, maxNozzleAngle);
        }

        private static bool HasAfterburner(UniAircraft aircraft)
        {
            var engines = aircraft?.Engines;
            if (engines == null) return false;

            foreach (var engine in engines)
                if (engine != null && engine.HasAfterburner)
                    return true;

            return false;
        }

        private static float GetMaxNozzleAngle(UniAircraft aircraft)
        {
            var engines = aircraft?.Engines;
            if (engines == null) return 0f;

            float max = 0f;
            foreach (var engine in engines)
                if (engine != null && engine.VTOLNozzleMax > max)
                    max = engine.VTOLNozzleMax;

            return max;
        }

        private void ReadFlags(UniAircraft aircraft, ref AircraftStatePacket packet)
        {
            // ── Flaps ── DIRECT API: UniAircraft.Flaps.AreFlapsDown is public
            var flaps = aircraft.Flaps;
            if (flaps != null)
                packet.FlapsDown = flaps.AreFlapsDown;

            // ── Gun firing ── DIRECT API: Gun2.IsFiring is a public field
            if (_cachedGun != null)
                packet.IsFiring = _cachedGun.IsFiring;

            // ── Gear down ──
            if (_cachedLandingGear != null && _getGearIsDown != null)
            {
                try { packet.GearDown = _getGearIsDown(_cachedLandingGear); }
                catch { packet.GearDown = true; }
            }
            else
            {
                packet.GearDown = true; // Safe default: gear down
            }

            // ── Weight on wheels ──
            if (_cachedLandingGear != null && _getWeightOnWheels != null)
            {
                try { packet.IsWeightOnWheels = _getWeightOnWheels(_cachedLandingGear); }
                catch { packet.IsWeightOnWheels = true; }
            }
            else
            {
                packet.IsWeightOnWheels = true; // Safe default: on ground
            }

            // ── Flare/Chaff firing ──
            ReadCountermeasureState(aircraft, ref packet);

            // ── NavMode (gun safety) ──
            ReadNavMode(aircraft, ref packet);
        }

        private void ReadCountermeasureState(UniAircraft aircraft, ref AircraftStatePacket packet)
        {
            if (_weaponControlsField == null) return;

            try
            {
                var weaponInput = _weaponControlsField.GetValue(aircraft);
                if (weaponInput == null) return;

                if (_getIsFlareFiring != null)
                    packet.IsFlareFiring = _getIsFlareFiring(weaponInput);

                if (_getIsChaffFiring != null)
                    packet.IsChaffFiring = _getIsChaffFiring(weaponInput);
            }
            catch { /* Countermeasure state non-critical */ }
        }

        private void ReadNavMode(UniAircraft aircraft, ref AircraftStatePacket packet)
        {
            packet.IsNavMode = true; // Default to safe (gun safety on)

            if (_fireControlField == null) return;

            try
            {
                var fc = _fireControlField.GetValue(aircraft);
                if (fc != null && _getIsNavMode != null)
                    packet.IsNavMode = _getIsNavMode(fc);
            }
            catch { /* NavMode non-critical — default to safe */ }
        }

        // ════════════════════════════════════════════════════════════════
        //  FlightInput helper
        // ════════════════════════════════════════════════════════════════

        /// <summary>
        /// Gets the live FlightInput object. Re-reads each frame because the reference
        /// can become stale when the pilot/aircraft is recycled.
        /// </summary>
        private object GetLiveFlightInput(UniAircraft aircraft)
        {
            // REFLECTION REQUIRED: FlightControls/FlightInput are internal fields
            // Prefer UniAircraft.FlightControls (reflects actual player stick input)
            if (_flightControlsField != null)
            {
                var fresh = _flightControlsField.GetValue(aircraft);
                if (fresh != null)
                {
                    _cachedFlightInput = fresh;
                    return fresh;
                }
            }

            // Fallback: UniPilot.FlightInput
            if (_flightInputField != null)
            {
                var pilot = aircraft.UniPilot; // DIRECT API: UniAircraft.UniPilot is public
                if (pilot != null)
                {
                    var fresh = _flightInputField.GetValue(pilot);
                    if (fresh != null)
                    {
                        _cachedFlightInput = fresh;
                        return fresh;
                    }
                }
            }

            return _cachedFlightInput;
        }

        // ════════════════════════════════════════════════════════════════
        //  Reflection initialization (one-time per aircraft)
        // ════════════════════════════════════════════════════════════════

        /// <summary>Initialize reflection caches for private/unverified fields.</summary>
        private void InitializeReflection(UniAircraft aircraft)
        {
            if (_reflectionInitialized) return;
            _reflectionInitialized = true;

            var acType = aircraft.GetType();
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            InitFlightInput(aircraft, acType, flags);
            InitEngine(aircraft, flags);
            InitLandingGear(aircraft, acType, flags);
            InitFlightStats(aircraft, acType, flags);
            InitBrake(aircraft, acType, flags);
            InitWeaponControls(aircraft, acType, flags);
            InitFireControl(aircraft, acType, flags);

            // Cache Gun2 — DIRECT API: Gun2 is a public MonoBehaviour
            _cachedGun = aircraft.GetComponentInChildren<Gun2>();
        }

        private void InitFlightInput(UniAircraft aircraft, Type acType, BindingFlags flags)
        {
            // REFLECTION REQUIRED: FlightControls is not a verified public member
            _flightControlsField = acType.GetField("FlightControls", flags);

            // REFLECTION REQUIRED: UniPilot.FlightInput is not verified
            var pilot = aircraft.UniPilot; // DIRECT API
            if (pilot != null)
            {
                var pilotType = pilot.GetType();
                _flightInputField = pilotType.GetField("FlightInput", flags);
            }

            // Determine FlightInput type from a live object
            object initFlightInput = null;
            if (_flightControlsField != null)
                initFlightInput = _flightControlsField.GetValue(aircraft);
            if (initFlightInput == null && _flightInputField != null && pilot != null)
                initFlightInput = _flightInputField.GetValue(pilot);

            _cachedFlightInput = initFlightInput;
            if (initFlightInput == null) return;

            var inputType = initFlightInput.GetType();

            // REFLECTION REQUIRED: FlightInput.Pitch/Roll/Yaw are private
            var pitchProp = inputType.GetProperty("Pitch", flags);
            var rollProp = inputType.GetProperty("Roll", flags);
            var yawProp = inputType.GetProperty("Yaw", flags)
                ?? inputType.GetProperty("Rudder", flags);

            var pitchField = inputType.GetField("pitch", flags)
                ?? inputType.GetField("Pitch", flags)
                ?? inputType.GetField("_pitch", flags);
            var rollField = inputType.GetField("roll", flags)
                ?? inputType.GetField("Roll", flags)
                ?? inputType.GetField("_roll", flags);
            var yawField = inputType.GetField("yaw", flags)
                ?? inputType.GetField("Yaw", flags)
                ?? inputType.GetField("rudder", flags)
                ?? inputType.GetField("Rudder", flags);

            _getPitch = CreateFloatGetter(pitchProp, pitchField, initFlightInput, "FlightInput.Pitch");
            _getRoll = CreateFloatGetter(rollProp, rollField, initFlightInput, "FlightInput.Roll");
            _getYaw = CreateFloatGetter(yawProp, yawField, initFlightInput, "FlightInput.Yaw");

            // REFLECTION REQUIRED: Throttle and afterburner on FlightInput
            _getInputThrottle = CreateFloatGetter(null, inputType.GetField("Throttle", flags),
                initFlightInput, "FlightInput.Throttle");
            _getInputAfterburner = CreateFloatGetter(null, inputType.GetField("Afterburner", flags),
                initFlightInput, "FlightInput.Afterburner");
            _getIsAfterburning = CreateBoolGetter(inputType.GetProperty("IsAfterburning", flags), null,
                initFlightInput, "FlightInput.IsAfterburning");

            // REFLECTION REQUIRED: StickAndRudder sub-object for raw input fallback
            _stickAndRudderField = inputType.GetField("StickAndRudder", flags);
            if (_stickAndRudderField != null)
            {
                var sarObj = _stickAndRudderField.GetValue(initFlightInput);
                if (sarObj != null)
                {
                    var sarType = sarObj.GetType();
                    var sarPitchProp = sarType.GetProperty("Pitch", flags);
                    var sarRollProp = sarType.GetProperty("Roll", flags);
                    var sarYawProp = sarType.GetProperty("Yaw", flags)
                        ?? sarType.GetProperty("Rudder", flags);
                    var sarPitchField = sarType.GetField("Pitch", flags)
                        ?? sarType.GetField("pitch", flags);
                    var sarRollField = sarType.GetField("Roll", flags)
                        ?? sarType.GetField("roll", flags);
                    var sarYawField = sarType.GetField("Yaw", flags)
                        ?? sarType.GetField("yaw", flags)
                        ?? sarType.GetField("Rudder", flags)
                        ?? sarType.GetField("rudder", flags);

                    _getSarPitch = CreateFloatGetter(sarPitchProp, sarPitchField, sarObj, "StickAndRudder.Pitch");
                    _getSarRoll = CreateFloatGetter(sarRollProp, sarRollField, sarObj, "StickAndRudder.Roll");
                    _getSarYaw = CreateFloatGetter(sarYawProp, sarYawField, sarObj, "StickAndRudder.Yaw");
                }
            }
        }

        private void InitEngine(UniAircraft aircraft, BindingFlags flags)
        {
            // DIRECT API: UniAircraft.Engines is public
            var engines = aircraft.Engines;
            if (engines == null || engines.Count == 0) return;

            var engine = engines[0];
            if (engine == null) return;

            var engineType = engine.GetType();

            // REFLECTION REQUIRED: UniEngine.Throttle/Afterburner fields not compile-time verified
            _getEngineThrottle = CreateFloatGetter(null, engineType.GetField("Throttle", flags),
                engine, "UniEngine.Throttle");
            _getEngineAfterburner = CreateFloatGetter(null, engineType.GetField("Afterburner", flags),
                engine, "UniEngine.Afterburner");

        }

        private void InitLandingGear(UniAircraft aircraft, Type acType, BindingFlags flags)
        {
            // REFLECTION REQUIRED: LandingGear field on UniAircraft not verified
            _landingGearField = acType.GetField("LandingGear", flags)
                ?? acType.GetField("landingGear", flags)
                ?? acType.GetField("_landingGear", flags);

            if (_landingGearField != null)
                _cachedLandingGear = _landingGearField.GetValue(aircraft);

            // Try property if field not found
            if (_cachedLandingGear == null)
            {
                _landingGearProp = acType.GetProperty("LandingGear", flags)
                    ?? acType.GetProperty("Gear", flags);
                if (_landingGearProp != null)
                    _cachedLandingGear = _landingGearProp.GetValue(aircraft);
            }

            if (_cachedLandingGear == null) return;

            var gearType = _cachedLandingGear.GetType();
            _getGearIsDown = CreateBoolGetter(gearType.GetProperty("IsGearLowered", flags), null,
                _cachedLandingGear, "LandingGear.IsGearLowered");
            _getWeightOnWheels = CreateBoolGetter(gearType.GetProperty("IsWeightOnWheels", flags), null,
                _cachedLandingGear, "LandingGear.IsWeightOnWheels");
        }

        private void InitFlightStats(UniAircraft aircraft, Type acType, BindingFlags flags)
        {
            // REFLECTION REQUIRED: FlightStats not in public API
            _flightStatsProp = acType.GetProperty("FlightStats", flags);
            _flightStatsField = acType.GetField("FlightStats", flags);

            if (_flightStatsProp != null)
                _cachedFlightStats = _flightStatsProp.GetValue(aircraft);
            else if (_flightStatsField != null)
                _cachedFlightStats = _flightStatsField.GetValue(aircraft);

            if (_cachedFlightStats == null) return;

            var statsType = _cachedFlightStats.GetType();
            _getSpeedKIAS = CreateFloatGetter(
                statsType.GetProperty("IndicatedAirspeedKnots", flags),
                statsType.GetField("IndicatedAirspeedKnots", flags),
                _cachedFlightStats, "FlightStats.IndicatedAirspeedKnots");
        }

        private void InitBrake(UniAircraft aircraft, Type acType, BindingFlags flags)
        {
            // REFLECTION REQUIRED: BrakeState accessibility unknown
            _getBrakeState = CreateFloatGetter(
                acType.GetProperty("BrakeState", flags),
                acType.GetField("BrakeState", flags),
                aircraft, "UniAircraft.BrakeState");
        }

        private void InitWeaponControls(UniAircraft aircraft, Type acType, BindingFlags flags)
        {
            // REFLECTION REQUIRED: WeaponControls not in public API
            _weaponControlsField = acType.GetField("WeaponControls", flags);
            if (_weaponControlsField == null) return;

            var wi = _weaponControlsField.GetValue(aircraft);
            if (wi == null) return;

            var wiType = wi.GetType();
            _getIsFlareFiring = CreateBoolGetter(null, wiType.GetField("IsFlareFiring", flags), wi, "WeaponControls.IsFlareFiring");
            _getIsChaffFiring = CreateBoolGetter(null, wiType.GetField("IsChaffFiring", flags), wi, "WeaponControls.IsChaffFiring");
        }

        private void InitFireControl(UniAircraft aircraft, Type acType, BindingFlags flags)
        {
            // REFLECTION REQUIRED: FireControl field on UniAircraft not compile-time verified
            _fireControlField = acType.GetField("FireControl", flags);
            if (_fireControlField == null) return;

            var fc = _fireControlField.GetValue(aircraft);
            if (fc == null) return;

            _getIsNavMode = CreateBoolGetter(fc.GetType().GetProperty("IsNavMode", flags), null, fc, "FireControl.IsNavMode");
        }

        // ════════════════════════════════════════════════════════════════
        //  Compiled float getters (Phase 2.2 — boxing-free hot-path reads)
        // ════════════════════════════════════════════════════════════════

        /// <summary>
        /// Builds a boxing-free <c>Func&lt;object,float&gt;</c> for a float-convertible
        /// property or field. Property wins over field, mirroring the prop-else-field
        /// priority the old read sites used. The delegate is compiled purely from
        /// member METADATA (instance is a per-call parameter cast to the member's
        /// declaring type) — it never captures an object instance, so it cannot go
        /// stale on its own; callers rebuild it wherever the raw MemberInfo caches
        /// used to be assigned.
        ///
        /// Missing members (both null) return a null getter, so read sites skip the
        /// read exactly like the old "if (memberInfo != null)" gates. If compilation
        /// or the one-time probe invocation fails (e.g. runtime visibility rules),
        /// this falls back to a reflection lambda with the exact legacy
        /// Convert.ToSingle(GetValue(...)) semantics — including exceptions
        /// surfacing through TryRead's throttled warning.
        /// </summary>
        private static Func<object, float> CreateFloatGetter(
            PropertyInfo prop, FieldInfo field, object probeInstance, string debugName)
        {
            MemberInfo member = prop != null ? (MemberInfo)prop : field;
            if (member == null) return null;

            try
            {
                var obj = Expression.Parameter(typeof(object), "o");
                var typed = Expression.Convert(obj, member.DeclaringType);
                Expression access = prop != null
                    ? Expression.Property(typed, prop)
                    : (Expression)Expression.Field(typed, field);
                var getter = Expression.Lambda<Func<object, float>>(CoerceToSingle(access), obj).Compile();

                // Probe once against the live init-time object so a JIT/visibility
                // failure surfaces here (→ reflection fallback) instead of as a
                // per-frame read failure. Side-effect free: the same member is
                // read every ReadState tick anyway.
                if (probeInstance != null)
                    getter(probeInstance);

                return getter;
            }
            catch (Exception ex)
            {
                Log.Warning("STATE-READ",
                    $"Compiled getter for '{debugName}' unavailable ({ex.GetType().Name}) — using reflection fallback");
                if (prop != null)
                    return o => Convert.ToSingle(prop.GetValue(o));
                return o => Convert.ToSingle(field.GetValue(o));
            }
        }

        /// <summary>
        /// Wraps a member-access expression so the result is a float. Float members
        /// pass through untouched; other primitives use the exact-match typed
        /// Convert.ToSingle overload (still box-free); anything exotic boxes into
        /// Convert.ToSingle(object) — identical to the legacy reflection read.
        /// </summary>
        private static Expression CoerceToSingle(Expression value)
        {
            if (value.Type == typeof(float))
                return value;

            var exact = typeof(Convert).GetMethod(nameof(Convert.ToSingle), new[] { value.Type });
            if (exact != null)
                return Expression.Call(exact, value);

            return Expression.Call(
                typeof(Convert).GetMethod(nameof(Convert.ToSingle), new[] { typeof(object) }),
                Expression.Convert(value, typeof(object)));
        }

        private static Func<object, bool> CreateBoolGetter(
            PropertyInfo prop, FieldInfo field, object probeInstance, string debugName)
        {
            MemberInfo member = prop != null ? (MemberInfo)prop : field;
            if (member == null) return null;

            try
            {
                var obj = Expression.Parameter(typeof(object), "o");
                var typed = Expression.Convert(obj, member.DeclaringType);
                Expression access = prop != null
                    ? Expression.Property(typed, prop)
                    : (Expression)Expression.Field(typed, field);
                Expression coerced = access.Type == typeof(bool)
                    ? access
                    : Expression.Call(
                        typeof(Convert).GetMethod(nameof(Convert.ToBoolean), new[] { typeof(object) }),
                        Expression.Convert(access, typeof(object)));
                var getter = Expression.Lambda<Func<object, bool>>(coerced, obj).Compile();
                if (probeInstance != null)
                    getter(probeInstance);
                return getter;
            }
            catch (Exception ex)
            {
                Log.Warning("STATE-READ",
                    $"Compiled bool getter for '{debugName}' unavailable ({ex.GetType().Name}) — using reflection fallback");
                if (prop != null)
                    return o => Convert.ToBoolean(prop.GetValue(o));
                return o => Convert.ToBoolean(field.GetValue(o));
            }
        }
    }
}
