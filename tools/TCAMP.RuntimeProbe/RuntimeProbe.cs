using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using Falcon.Damage;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using Falcon.Weapons;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TCAMultiplayer;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;
using MultiplayerGameMode = TCAMultiplayer.Core.MultiplayerGameMode;
using LobbySpawnType = TCAMultiplayer.Core.LobbySpawnType;
using Flare = Falcon.Targeting.Flare;

namespace TCAMP.RuntimeProbe
{
    // Test-copy plugin only. No listeners, no network API, inert without an explicit command-line path.
    [BepInPlugin("com.tcamp.runtimeprobe", "TCAMP native verification", "1.0.0")]
    [BepInDependency("com.tcamp.mod")]
    [DefaultExecutionOrder(10000)]
    public sealed partial class RuntimeProbe : BaseUnityPlugin
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private string _directory, _lastId;
        private float _nextPoll;
        private Harmony _harmony;
        private PluginRunner _runner;
        private bool _holdAircraft;
        private static bool _holdPhysics;
        private static readonly HashSet<byte> Suppressed = new HashSet<byte>();
        private static int _suppressedCount;
        private static int _spoofEventCount;
        private static float _gunUntil = -1;
        private bool _silent;
        private bool _performanceRun;
        private int _performancePreOverrideCap;
        private int _testFrameRate = 60;
        private readonly Dictionary<string, int> _runtimeFaults = new Dictionary<string, int>();
        private static RuntimeProbe _active;
        private static bool _driveMotion;
        private static Vector3 _driveVelocity;
        private static Vector3 _driveAcceleration;
        private static bool _driveAlignVelocity;
        private static float _driveYawDegreesPerSecond;
        private UniAircraft _drivenAircraft;
        private bool _drivenWasKinematic;
        private Quaternion _drivenRotation;
        private double _driveX, _driveY, _driveZ;
        private double _driveStartHostTime;
        private bool _driveUseHostClock;
        private float _driveStartedAt, _driveAppliedAt;
        private int _driveApplications, _driveSamples, _nativeFixedCalls;
        private bool _trackAimEnabled;
        private ulong _trackAimTarget;
        private bool _trackAimLead = true;
        private bool _trackAimBallisticDrop = true;
        private float _trackAimMissMeters;
        private readonly List<object> _nativeEvents = new List<object>();
        private readonly Dictionary<ulong, BirthObservation> _births = new Dictionary<ulong, BirthObservation>();

        private sealed class BirthObservation
        {
            public ulong id, owner;
            public string kind, archetype;
            public float receivedAt, createdAt = -1, removedAt = -1;
            public int receivedFrame, createdFrame = -1, attempts;
        }

        private void Awake()
        {
            string flag = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--tcamp-probe="));
            if (flag == null) { enabled = false; return; }
            _directory = Path.GetFullPath(flag.Substring("--tcamp-probe=".Length));
            _performanceRun = Environment.GetCommandLineArgs().Contains("--tcamp-probe-performance");
            _holdAircraft = Environment.GetCommandLineArgs().Contains("--tcamp-probe-hold");
            _holdPhysics = _holdAircraft;
            Directory.CreateDirectory(_directory);
            Application.logMessageReceived += CaptureRuntimeFault;
            _harmony = new Harmony("com.tcamp.runtimeprobe");
            _silent = Environment.GetCommandLineArgs().Contains("--tcamp-probe-silent");
            if (_silent)
            {
                foreach (string name in new[] { "Assembly-CSharp-firstpass", "Rewired_Core", "UnityEngine.InputLegacyModule", "UnityEngine.CoreModule", "Assembly-CSharp" })
                    if (!File.Exists(Path.Combine(_directory, "isolation-" + name + ".txt")))
                    { Application.Quit(); throw new InvalidOperationException("Pre-start isolation missing for " + name); }
                AudioListener.volume = 0;
                Application.targetFrameRate = 60;
            }
            _harmony.Patch(typeof(PacketRouter).GetMethod("Route"), prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(Route)));
            _harmony.Patch(typeof(Gun2).GetMethod("Update"), prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(ForceGun)));
            var setSpoofed = AccessTools.Method(typeof(Falcon.Stores.Seeker), "SetSpoofedBy");
            if (setSpoofed != null) _harmony.Patch(setSpoofed, postfix: new HarmonyMethod(typeof(RuntimeProbe), nameof(ObserveSeekerSpoofed)));
            _harmony.Patch(AccessTools.Method(typeof(UniAircraft), "FixedUpdate"),
                prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(AllowConsistencyAircraftPhysics)),
                postfix: new HarmonyMethod(typeof(RuntimeProbe), nameof(HoldPhysics)));
            _harmony.Patch(AccessTools.Method(typeof(LocalAircraftStateReader), "ReadState", new[] { typeof(UniAircraft), typeof(ulong), typeof(float) }),
                prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(PrepareNativeMotionSample)));
            _active = this;
            InitializePerformance();
            if (!_performanceRun)
            {
            InitializeSessionChecks();
            var nativeWorld = typeof(Plugin).Assembly.GetType("TCAMultiplayer.Sync.NativeWorldReplication", true);
            _harmony.Patch(AccessTools.Method(nativeWorld, "OnRecord"), prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(ObserveRecord)));
            _harmony.Patch(AccessTools.Method(nativeWorld, "TryApply"), postfix: new HarmonyMethod(typeof(RuntimeProbe), nameof(ObserveApplied)));
            _harmony.Patch(AccessTools.Method(nativeWorld, "OnRemoved"), prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(ObserveRemoved)));
            _harmony.Patch(AccessTools.Method(typeof(Bullet2Manager), "FireBullet"), postfix: new HarmonyMethod(typeof(RuntimeProbe), nameof(ObserveBullet)));
            _harmony.Patch(AccessTools.Method(typeof(Falcon.Stores.Munition), "Launch"), postfix: new HarmonyMethod(typeof(RuntimeProbe), nameof(ObserveLaunch)));
            }
            Write("ready.json", new { pid = System.Diagnostics.Process.GetCurrentProcess().Id,
                startedUtc = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().ToString("o"),
                batchMode = Application.isBatchMode, graphics = SystemInfo.graphicsDeviceType.ToString(), silent = _silent,
                performanceMode = _performanceRun,
                gameModule = typeof(UniAircraft).Assembly.ManifestModule.ModuleVersionId,
                pluginModule = typeof(Plugin).Assembly.ManifestModule.ModuleVersionId });
        }

        private int _zeroLookRotationStackLogs;

        private void CaptureRuntimeFault(string message, string stack, LogType type)
        {
            if (message != null && message.IndexOf("Look rotation viewing vector is zero", StringComparison.OrdinalIgnoreCase) >= 0
                && _zeroLookRotationStackLogs < 8)
            {
                _zeroLookRotationStackLogs++;
                string trace = !string.IsNullOrEmpty(stack) ? stack : Environment.StackTrace;
                string shortStack = string.Join(" <- ", (trace ?? "").Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).Take(8));
                TCAMultiplayer.Core.Log.Info("PROBE-DIAG", "Zero LookRotation stack: " + shortStack);
            }
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            string key = type + ": " + message + "\n" + string.Join("\n", (stack ?? "").Split('\n').Take(5));
            if (_runtimeFaults.TryGetValue(key, out int count)) _runtimeFaults[key] = count + 1;
            else if (_runtimeFaults.Count < 64) _runtimeFaults.Add(key, 1);
        }

        private object AudioStatus()
        {
            if (!_silent) return new { disabled = false };
            var type = AccessTools.TypeByName("FMODUnity.RuntimeManager");
            var core = type?.GetProperty("CoreSystem", BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null);
            if (core == null) throw new InvalidOperationException("FMOD output cannot be verified");
            var method = core.GetType().GetMethod("getOutput");
            var args = new object[] { Activator.CreateInstance(method.GetParameters()[0].ParameterType.GetElementType()) };
            object result = method.Invoke(core, args);
            string output = args[0].ToString();
            if (output != "NOSOUND" || result.ToString() != "OK")
            { Application.Quit(); throw new InvalidOperationException("Unexpected audio output: " + output); }
            return new { disabled = true, output, result = result.ToString() };
        }

        private static bool Route(ulong fromPeerId, byte[] data)
        {
            if (_active != null && _active.TryHoldConsistencyPacket(fromPeerId, data)) return false;
            if (_active != null && _active.TryHoldConsistencyWorldPacket(fromPeerId, data)) return false;
            if (_active != null && _active.TryHoldDestructionRecord(fromPeerId, data)) return false;
            if (_active != null && _active.TryHoldReviewPacket(fromPeerId, data)) return false;
            if (_active != null && _active.TrySuppressCameraDemoPacket(data)) return false;
            if (data == null || data.Length == 0 || !Suppressed.Contains(data[0])) return true;
            _suppressedCount++;
            return false;
        }

        private static void ObserveSeekerSpoofed() => _spoofEventCount++;

        private static void ForceGun(Gun2 __instance)
        {
            if (_gunUntil < 0 || UniAircraft.Player == null || __instance != UniAircraft.Player.FireControl?.Gun) return;
            __instance.IsFiring = Time.unscaledTime < _gunUntil;
            if (!__instance.IsFiring) _gunUntil = -1;
        }

        private static void HoldPhysics(UniAircraft __instance)
        {
            if (!_holdPhysics || __instance != UniAircraft.Player) return;
            if (_active != null) _active._nativeFixedCalls++;
            if (_driveMotion && _active != null) _active.ApplyControlledMotion(__instance, Time.fixedTime);
            else __instance.Rigidbody.constraints = RigidbodyConstraints.FreezeAll;
            if (_active != null && _active._trackAimEnabled) _active.ApplyTrackAim(__instance);
        }

        private void ApplyTrackAim(UniAircraft shooter)
        {
            if (!_trackAimEnabled || shooter == null || _runner == null) return;
            var session = Read(_runner, "_activeSession") as GameSession;
            if (session == null) return;
            var aimTarget = Aircraft(session, _trackAimTarget);
            var gun = shooter.FireControl?.Gun;
            var firePoint = gun?.Barrels != null && gun.Barrels.Count > 0 ? gun.Barrels[0]?.FirePoint : null;
            if (aimTarget == null || aimTarget == shooter || firePoint == null) return;

            Vector3 tgtPos = aimTarget.transform.position;
            Vector3 tgtVel = aimTarget.Target != null ? aimTarget.Target.Velocity : Vector3.zero;
            Vector3 shooterVel = shooter.Target != null ? shooter.Target.Velocity : Vector3.zero;
            Vector3 origin = firePoint.position;
            float mv = Math.Max(100f, gun.GunData?.Gun?.MuzzleVelocity ?? 1300f);

            float grav = 2.5f;
            if (_trackAimBallisticDrop)
            {
                var belt = gun.AmmoBelt;
                var beltData = Read(belt, "Data") as List<BulletData>;
                int beltIdx = (int?)Read(belt, "Index") ?? 0;
                BulletData nextRound = (beltData != null && beltData.Count > 0)
                    ? beltData[Math.Abs(beltIdx) % beltData.Count]
                    : Falcon.GameDataBullets.GetByName(gun.GunData?.Bullet);
                if (nextRound != null) grav = nextRound.Gravity;
            }

            // Iterative visual lead solver using ONLY what this peer sees on screen.
            Vector3 aimPt = tgtPos;
            float flightSec = Vector3.Distance(origin, tgtPos) / mv;
            for (int iter = 0; iter < 3; iter++)
            {
                aimPt = tgtPos;
                if (_trackAimLead)
                    aimPt += (tgtVel - shooterVel) * flightSec;
                if (_trackAimBallisticDrop)
                    aimPt += Vector3.up * (0.5f * grav * Mathf.Abs(Physics.gravity.y) * flightSec * flightSec);
                flightSec = Vector3.Distance(origin, aimPt) / mv;
            }

            if (Math.Abs(_trackAimMissMeters) > 0.01f)
            {
                // Offset vertically above the target so intentional miss tests are orthogonal
                // to horizontal target motion and time-lag axes.
                aimPt += Vector3.up * _trackAimMissMeters;
            }

            Vector3 dir = (aimPt - origin).normalized;
            if (dir.sqrMagnitude < 0.5f) return;
            Quaternion delta = Quaternion.FromToRotation(firePoint.forward, dir);
            Vector3 prevFirePos = firePoint.position;
            shooter.transform.rotation = delta * shooter.transform.rotation;
            shooter.transform.position += prevFirePos - firePoint.position;
            if (shooter.Rigidbody != null)
            {
                shooter.Rigidbody.rotation = shooter.transform.rotation;
                shooter.Rigidbody.position = shooter.transform.position;
                shooter.Rigidbody.angularVelocity = Vector3.zero;
            }
            Physics.SyncTransforms();
        }

        private static void PrepareNativeMotionSample(UniAircraft __0, float __2)
        {
            if (!_driveMotion || _active == null || __0 != UniAircraft.Player) return;
            _active._driveSamples++;
            // Prepare the real native body before the UNCHANGED production reader.
            // Do not replace its packet, timestamp, velocities or authority result.
            _active.ApplyControlledMotion(__0, __2);
            if (_active._trackAimEnabled) _active.ApplyTrackAim(__0);
        }

        private void ApplyControlledMotion(UniAircraft aircraft, float simulationTime)
        {
            if (!_driveMotion || aircraft == null || aircraft != _drivenAircraft) return;
            var origin = Read(_runner, "_originService") as FloatingOriginService;
            if (origin == null) throw new InvalidOperationException("Controlled native motion has no origin service");
            double elapsed;
            bool waitingForStart = false;
            if (_driveUseHostClock)
            {
                double hostNow = ConsistencyHostTime(Read(Read(_runner, "_world"), "_inputs"));
                if (hostNow < _driveStartHostTime)
                {
                    elapsed = 0;
                    waitingForStart = true;
                }
                else
                {
                    elapsed = hostNow - _driveStartHostTime;
                }
            }
            else
            {
                elapsed = Math.Max(0, simulationTime - _driveStartedAt);
            }
            ControlledMotionAt(elapsed, out double x, out double y, out double z,
                out Vector3 velocity, out Quaternion rotation);
            if (waitingForStart) velocity = Vector3.zero;
            Vector3 position = origin.AbsoluteToLocal(x, y, z);
            var body = aircraft.Rigidbody;
            // UniAircraft.FixedUpdate toggles native isKinematic/constraints.
            // Allow translation while the test driver owns this body's path.
            // Absolute anchoring makes repeat calls at one tick idempotent and
            // avoids accumulating render/physics order or floating-origin error.
            body.isKinematic = false;
            body.constraints = RigidbodyConstraints.FreezeRotation;
            aircraft.transform.SetPositionAndRotation(position, rotation);
            body.position = position; body.rotation = rotation;
            body.velocity = velocity; body.angularVelocity = waitingForStart ? Vector3.zero : Vector3.up * (_driveYawDegreesPerSecond * Mathf.Deg2Rad);
            Physics.SyncTransforms();
            _driveAppliedAt = simulationTime; _driveApplications++;
        }

        private void StopControlledMotion()
        {
            _driveMotion = false;
            _driveUseHostClock = false;
            _driveStartHostTime = 0;
            _driveAcceleration = Vector3.zero;
            _driveAlignVelocity = false;
            if (_drivenAircraft != null)
            {
                var body = _drivenAircraft.Rigidbody;
                if (!body.isKinematic) { body.velocity = Vector3.zero; body.angularVelocity = Vector3.zero; }
                body.isKinematic = _drivenWasKinematic;
                body.constraints = _holdAircraft ? RigidbodyConstraints.FreezeAll : RigidbodyConstraints.None;
            }
            _drivenAircraft = null;
        }

        private object ControlledMotionStatus()
        {
            double elapsed = Math.Max(0, _driveAppliedAt - _driveStartedAt);
            ControlledMotionAt(elapsed, out double x, out double y, out double z,
                out Vector3 velocity, out Quaternion rotation);
            return new { enabled = _driveMotion, applications = _driveApplications, nativeSamples = _driveSamples,
                nativeFixedCalls = _nativeFixedCalls, startedAt = _driveStartedAt, appliedAt = _driveAppliedAt,
                startAbsolutePosition = new[] { _driveX, _driveY, _driveZ },
                startRotation = new[] { _drivenRotation.x, _drivenRotation.y, _drivenRotation.z, _drivenRotation.w },
                initialVelocity = Coordinates(_driveVelocity), yawDegreesPerSecond = _driveYawDegreesPerSecond,
                expectedAbsolutePosition = new[] { x, y, z }, expectedRotation = new[] { rotation.x, rotation.y, rotation.z, rotation.w },
                velocity = Coordinates(velocity), instance = _drivenAircraft != null ? _drivenAircraft.GetInstanceID() : 0,
                boundary = "Analytic owner-only native Rigidbody trajectory, applied before unchanged production capture. No remote writes; not ordinary free flight." };
        }

        private void ControlledMotionAt(double elapsed, out double x, out double y, out double z,
            out Vector3 velocity, out Quaternion rotation)
        {
            double omega = _driveYawDegreesPerSecond * (Math.PI / 180), angle = omega * elapsed;
            if (Math.Abs(omega) < 1e-9)
            {
                double halfT2 = 0.5 * elapsed * elapsed;
                x = _driveX + _driveVelocity.x * elapsed + _driveAcceleration.x * halfT2;
                y = _driveY + _driveVelocity.y * elapsed + _driveAcceleration.y * halfT2;
                z = _driveZ + _driveVelocity.z * elapsed + _driveAcceleration.z * halfT2;
                velocity = _driveVelocity + _driveAcceleration * (float)elapsed;
                rotation = (_driveAlignVelocity && velocity.sqrMagnitude > 1f)
                    ? Quaternion.LookRotation(velocity.normalized, Vector3.up)
                    : _drivenRotation;
                return;
            }
            double sin = Math.Sin(angle), cos = Math.Cos(angle);
            x = _driveX + (_driveVelocity.x * sin + _driveVelocity.z * (1 - cos)) / omega;
            y = _driveY + _driveVelocity.y * elapsed + 0.5 * _driveAcceleration.y * elapsed * elapsed;
            z = _driveZ + (_driveVelocity.z * sin - _driveVelocity.x * (1 - cos)) / omega;
            velocity = new Vector3((float)(_driveVelocity.x * cos + _driveVelocity.z * sin),
                _driveVelocity.y + _driveAcceleration.y * (float)elapsed,
                (float)(_driveVelocity.z * cos - _driveVelocity.x * sin));
            rotation = Quaternion.AngleAxis((float)(_driveYawDegreesPerSecond * elapsed), Vector3.up) * _drivenRotation;
        }

        private static bool Transient(string kind) => kind == "Bullet" || kind == "Countermeasure" || kind == "Munition" || kind == "Bomblet";

        private static void ObserveRecord(object __0)
        {
            if (_active == null || !Transient(Read(__0, "Kind")?.ToString())) return;
            ulong id = (ulong)Read(__0, "Id");
            if (_active._births.ContainsKey(id) || _active._births.Count >= 2048) return;
            _active._births.Add(id, new BirthObservation { id = id, owner = (ulong)Read(__0, "Owner"),
                kind = Read(__0, "Kind").ToString(), archetype = (string)Read(__0, "Archetype"),
                receivedAt = Time.realtimeSinceStartup, receivedFrame = Time.frameCount });
        }

        private static void ObserveApplied(object __0, bool __result)
        {
            var record = Read(__0, "Record");
            if (_active == null || record == null || !_active._births.TryGetValue((ulong)Read(record, "Id"), out var birth)) return;
            birth.attempts++;
            // Success alone may mean an expired record: require an actual native object.
            if (__result && Read(__0, "Native") is Component native && native != null && birth.createdAt < 0)
            {
                if (native is Bullet2 bullet && !bullet.IsActive) return;
                birth.createdAt = Time.realtimeSinceStartup; birth.createdFrame = Time.frameCount;
            }
        }

        private static void ObserveRemoved(ulong __0)
        {
            if (_active != null && _active._births.TryGetValue(__0, out var birth)) birth.removedAt = Time.realtimeSinceStartup;
        }

        private ulong PeerFor(Target target)
        {
            var session = Read(_runner, "_activeSession") as GameSession;
            return session?.Players.Keys.FirstOrDefault(peer => Aircraft(session, peer)?.Target == target) ?? 0;
        }

        private static float[] Coordinates(Vector3 value) => new[] { value.x, value.y, value.z };

        private static void ObserveBullet(Target __0, Bullet2 __result)
        {
            if (_active == null || __result == null || !__result.IsActive || _active._nativeEvents.Count >= 2048) return;
            _active._nativeEvents.Add(new { kind = "Bullet", peer = _active.PeerFor(__0),
                archetype = __result.Data?.Name, frame = Time.frameCount, simulationTime = Time.fixedTime,
                at = Time.realtimeSinceStartup, instance = __result.GetInstanceID() });
        }

        private static void ObserveLaunch(Falcon.Stores.Munition __instance, Vector3 __0)
        {
            if (_active == null || !__instance.IsLaunched || _active._nativeEvents.Count >= 2048) return;
            _active._nativeEvents.Add(new { kind = "Munition", peer = _active.PeerFor(__instance.Ownship),
                archetype = __instance.Data?.Name, at = Time.realtimeSinceStartup, frame = Time.frameCount,
                inherited = Coordinates(__0), launchedVelocity = Coordinates(__instance.GetVelocity()), instance = __instance.GetInstanceID() });
        }

        private void Update()
        {
            _performancePreOverrideCap = Application.targetFrameRate;
            if (_silent && Application.targetFrameRate != _testFrameRate) Application.targetFrameRate = _testFrameRate;
            TickPerformance();
            TickPerformanceWorkload();
            TickFollowupControls();
            if (_holdAircraft && UniAircraft.Player != null)
            {
                if (_driveMotion) ApplyControlledMotion(UniAircraft.Player, Time.fixedTime);
                else UniAircraft.Player.Rigidbody.constraints = RigidbodyConstraints.FreezeAll;
                if (_trackAimEnabled) ApplyTrackAim(UniAircraft.Player);
            }
            if (Time.unscaledTime < _nextPoll) return;
            _nextPoll = Time.unscaledTime + .1f;
            if (_runner == null) _runner = Object.FindAnyObjectByType<PluginRunner>();
            string path = Path.Combine(_directory, "command.json");
            if (!File.Exists(path)) return;
            JObject command;
            try { command = JObject.Parse(File.ReadAllText(path)); }
            catch (IOException) { return; }
            catch (JsonException) { return; }
            string id = (string)command["id"];
            if (string.IsNullOrEmpty(id) || id == _lastId) return;
            _lastId = id;
            try { Write("result.json", new { id, ok = true, result = Execute(command) }); }
            catch (Exception ex) { Write("result.json", new { id, ok = false, error = ex.ToString() }); }
        }

        private void LateUpdate()
        {
            if (_silent) Application.targetFrameRate = _testFrameRate;
            TickVideoCapture();
            TickUiShowcaseCapture();
        }

        private void FixedUpdate() { TickPerformanceFixed(); TickAgentTelemetry(); }

        private object Execute(JObject command)
        {
            var session = Read(_runner, "_activeSession") as GameSession;
            var lobby = Read(_runner, "_lobby") as LobbyManager;
            var connection = Read(_runner, "_connection") as ConnectionManager;
            string action = (string)command["action"];
            switch (action)
            {
                case "status": return Snapshot(session);
                case "mod_api": return ModApiProbe(command);
                case "agent_telemetry": return AgentTelemetry(session, command);
                case "video_capture": return VideoCapture(session, command);
                case "performance": return Performance(session, command);
                case "performance_workload": return PerformanceWorkload(session, command);
                case "repair_trace": return RepairTrace(session, command);
                case "camera_lifetime": return CameraLifetime(command);
                case "camera_demo": return ExecuteCameraDemo(session, command);
                case "followup_controls": return FollowupControls(session, command);
                case "followup_bullet_control": return FollowupBulletControl(session);
                case "motion_trace":
                    if ((string)command["op"] == "disable")
                    {
                        ShutdownMotionTrace();
                        return new { hooksInstalled = Harmony.HasAnyPatches(MtHarmonyId), boundary = "Test observer unpatched outside capture" };
                    }
                    return MotionTrace(session, command);
                case "consistency_aircraft": return ConsistencyAircraft(session, command);
                case "consistency_hold": return ConsistencyHold(session, command);
                case "consistency_world": return ConsistencyWorld(session, command);
                case "consistency_review_controls": return ConsistencyReviewControls(session, command);
                case "destruction_observe": return ObserveAircraftDestruction(session, command);
                case "destruction_hold": return HoldAircraftDestruction(session, command);
                case "runtime_faults": return new Dictionary<string, int>(_runtimeFaults);
                case "manual_connection": return ManualConnection(command);
                case "connection_setup": return ConnectionSetup();
                case "prepare_unstarted_steam":
                    if (connection == null || connection.HasSession) throw new InvalidOperationException("Requires idle connection manager");
                    connection.SetTransport(new TCAMultiplayer.Transport.SteamP2PTransport(connection.Config));
                    return ConnectionSetup();
                case "camera_diagnostics": return CameraDiagnostics();
                case "gear_destroy": return DestroyObservedGear(session, command);
                case "review_campaign": return ReviewCampaign(session, command);
                case "review_packet_hold": return ReviewPacketHold(session, command);
                case "review_state": return ReviewState(session);
                case "review_rearm": return ReviewRearm(command);
                case "review_catalog": return ReviewCatalog(command);
                case "aircraft_catalog": return LoadoutHelper.GetAircraftNames();
                case "test_frame_rate":
                    int testFrameRate = (int)command["fps"];
                    if (!_silent || (testFrameRate != 15 && testFrameRate != 30 && testFrameRate != 60)) throw new ArgumentOutOfRangeException("fps");
                    _testFrameRate = Application.targetFrameRate = testFrameRate;
                    return new { requested = _testFrameRate, boundary = "Headless process cap, not rendered performance" };
                case "radar_sequence":
                    var radarSync = Read(_runner, "_radarSync") ?? throw new InvalidOperationException("Radar adapter absent");
                    var sequenceField = radarSync.GetType().GetField("_lockSequence", Members) ?? throw new MissingFieldException("Radar source sequence");
                    sequenceField.SetValue(radarSync, (uint)command["value"]);
                    return new { sequence = sequenceField.GetValue(radarSync), boundary = "Outgoing counter setup only; subsequent native radar action uses production sender" };
                case "probe_observations":
                    var observations = new { events = _nativeEvents.ToArray(), births = _births.Values.ToArray() };
                    if ((bool?)command["clear"] == true) { _nativeEvents.Clear(); _births.Clear(); }
                    return observations;
                case "world_records":
                    var worldRecords = Read(Read(Read(_runner, "_world"), "World"), "Objects") as IDictionary;
                    if (worldRecords == null) throw new InvalidOperationException("World records unavailable");
                    return worldRecords.Values.Cast<object>().Where(r => command["kind"] == null || Read(r, "Kind").ToString() == (string)command["kind"])
                        .Select(r => new { id = Read(r, "Id"), owner = Read(r, "Owner"), life = Read(r, "Life"), kind = Read(r, "Kind").ToString(),
                            version = Read(r, "Version"), capturedAt = Read(r, "CapturedAt"), archetype = Read(r, "Archetype"),
                            payload = Read(r, "Payload"), actor = ActorState(r) }).ToArray();
                case "ammo_belts":
                    var beltAircraft = UniAircraft.Player ?? throw new InvalidOperationException("Local aircraft absent");
                    if (!Falcon.GameDataLoadouts.AircraftToAmmoBeltSelections.TryGetValue(beltAircraft.Data.Name, out var availableBelts))
                        return new object[0];
                    return availableBelts.Select(b => new { name = b.Name, rounds = b.Ammo.Select(Falcon.GameDataBullets.GetByName)
                        .Where(bullet => bullet != null).Select(bullet => new { name = bullet.Name,
                            damage = bullet.ImpactDamage, penetration = bullet.ImpactPenetration,
                            splashDamage = bullet.SplashDamage, splashPenetration = bullet.SplashPenetration }).ToArray() }).ToArray();
                case "select_belt":
                    var beltFlight = Falcon.Game2.FlightGame.Instance;
                    if (beltFlight == null || !beltFlight.GetIsRearmAllowed()) throw new InvalidOperationException("Native game does not permit belt selection here");
                    string beltName = (string)command["name"];
                    if (!Falcon.GameDataLoadouts.AircraftToAmmoBeltSelections.TryGetValue(UniAircraft.Player.Data.Name, out var validBelts)
                        || !validBelts.Any(b => b.Name == beltName)) throw new ArgumentException("Belt absent from native aircraft catalogue");
                    // Exact native selector target, intercepted by production AmmoBeltPatch.
                    UniAircraft.Player.Stores.LoadAmmoBelt(beltName);
                    break;
                case "gun_once":
                    var singleGun = UniAircraft.Player?.FireControl?.Gun;
                    if (singleGun == null || !singleGun.HasAmmo() || singleGun.IsFiring || _gunUntil >= 0)
                        throw new InvalidOperationException("One native barrel batch requires an idle loaded local gun");
                    AccessTools.Method(typeof(Gun2), "FireFromNextBarrel").Invoke(singleGun, new object[] { (double)Time.time });
                    return new { ammo = singleGun.Ammo, belt = BeltSnapshot(singleGun) };
                case "test_motion":
                    if (!_holdAircraft || UniAircraft.Player == null) throw new InvalidOperationException("Controlled motion requires held local aircraft");
                    float yawRate = (float?)command["yawDegreesPerSecond"] ?? 0;
                    if (float.IsNaN(yawRate) || float.IsInfinity(yawRate) || Math.Abs(yawRate) > 30)
                        throw new ArgumentOutOfRangeException("yawDegreesPerSecond");
                    StopControlledMotion();
                    if (!(bool)command["enabled"]) return ControlledMotionStatus();
                    _driveVelocity = command["velocity"] == null ? Vector3.zero : Vector(command["velocity"], 300);
                    _driveAcceleration = command["acceleration"] == null ? Vector3.zero : Vector(command["acceleration"], 60);
                    _driveAlignVelocity = (bool?)command["alignForward"] == true;
                    _driveYawDegreesPerSecond = yawRate;
                    var driveOrigin = Read(_runner, "_originService") as FloatingOriginService;
                    if (driveOrigin == null) throw new InvalidOperationException("Controlled native motion has no origin service");
                    _drivenAircraft = UniAircraft.Player;
                    _drivenWasKinematic = _drivenAircraft.Rigidbody.isKinematic;
                    _drivenRotation = _drivenAircraft.Rigidbody.rotation;
                    if (command["absoluteStart"] != null)
                    {
                        var absStart = command["absoluteStart"].Values<double>().ToArray();
                        if (absStart.Length != 3 || absStart.Any(v => double.IsNaN(v) || double.IsInfinity(v) || Math.Abs(v) > 500000))
                            throw new ArgumentException("absoluteStart must have three finite bounded components");
                        _driveX = absStart[0]; _driveY = absStart[1]; _driveZ = absStart[2];
                    }
                    else
                    {
                        driveOrigin.LocalToAbsolute(_drivenAircraft.Rigidbody.position, out _driveX, out _driveY, out _driveZ);
                    }
                    if (command["offset"] != null)
                    {
                        var offset = Vector(command["offset"], 10000);
                        _driveX += offset.x; _driveY += offset.y; _driveZ += offset.z;
                    }
                    if ((bool?)command["alignForward"] == true)
                    {
                        if (_driveVelocity.sqrMagnitude < 1) throw new ArgumentException("alignForward requires finite nonzero velocity");
                        _drivenRotation = Quaternion.LookRotation(_driveVelocity.normalized, Vector3.up);
                    }
                    if (command["startHostTime"] != null)
                    {
                        double startHost = (double)command["startHostTime"];
                        if (double.IsNaN(startHost) || double.IsInfinity(startHost) || startHost < 0)
                            throw new ArgumentOutOfRangeException("startHostTime");
                        _driveUseHostClock = true;
                        _driveStartHostTime = startHost;
                    }
                    else
                    {
                        _driveUseHostClock = false;
                        _driveStartHostTime = 0;
                    }
                    _driveStartedAt = _driveAppliedAt = Time.fixedTime;
                    _driveApplications = _driveSamples = _nativeFixedCalls = 0;
                    _driveMotion = true;
                    ApplyControlledMotion(_drivenAircraft, Time.fixedTime);
                    return ControlledMotionStatus();
                case "simulation_rate":
                    float simulationRate = (float)command["rate"];
                    if (float.IsNaN(simulationRate) || simulationRate < .5f || simulationRate > 1.25f) throw new ArgumentOutOfRangeException("rate");
                    Time.timeScale = simulationRate;
                    return new { rate = Time.timeScale, fixedStep = Time.fixedDeltaTime };
                case "gun_info":
                    return session.Players.Keys.Select(peer => {
                        var gun = Aircraft(session, peer)?.FireControl?.Gun;
                        return new { peer, ammo = gun?.Ammo, sequential = gun?.GunData?.Gun?.UseSequentialFiring, barrels = gun?.Barrels?.Select((b, i) => new {
                            index = i, sound = b != null && Read(b, "Sound") is Object sound && sound != null,
                            looping = b == null ? null : Read(b, "IsLoopingFireAudio") }).ToArray() };
                    }).ToArray();
                case "mod_profile_status": return new {
                    active = TCAMultiplayer.Compatibility.ModProfileRuntime.Active?.Hash,
                    complete = TCAMultiplayer.Compatibility.ModProfileRuntime.LoadComplete,
                    error = TCAMultiplayer.Compatibility.ModProfileRuntime.Error,
                    changed = TCAMultiplayer.Compatibility.ModProfileRuntime.ContentChanged,
                    modsRoot = TCAMultiplayer.Compatibility.ModProfileRuntime.ModsPath(),
                    orderPath = TCAMultiplayer.Compatibility.ModProfileRuntime.OrderPath(),
                    normalOrderPath = Falcon.Constants.Directories.ModLoadOrderFilePath,
                    store = TCAMultiplayer.Compatibility.ModProfileRuntime.Store?.Root,
                    mods = Falcon.GameData.Mods.Select(m => new { name = m.Definition.Name, enabled = m.IsEnabled, loaded = m.IsLoaded, error = m.HasError, path = m.Paths.BasePath }).ToArray() };
                case "mod_profile_prepare":
                    var store = TCAMultiplayer.Compatibility.ModProfileRuntime.Store;
                    var sources = new List<TCAMultiplayer.Compatibility.ModProfileSource>();
                    foreach (string name in new[] { "TCAMP isolated Alpha", "TCAMP isolated Beta" })
                    {
                        string source = Path.Combine(store.Root, "probe-source", name); Directory.CreateDirectory(source);
                        File.WriteAllText(Path.Combine(source, "Mod.json"), JsonConvert.SerializeObject(new { Name = name, Description = "Isolated native profile verification", Assets = new string[0] }));
                        Directory.CreateDirectory(Path.Combine(source, "Data", "Database"));
                        File.WriteAllText(Path.Combine(source, "Data", "Database", "TCAMPVerification.json"), "[]" + new string(' ', name.EndsWith("Alpha") ? 524288 : 524295));
                        sources.Add(new TCAMultiplayer.Compatibility.ModProfileSource { Name = name, Id = "native:" + name, Source = "Native probe", Root = source });
                    }
                    var profile = TCAMultiplayer.Compatibility.ModProfileManifest.Capture(TCAMultiplayer.Compatibility.ModProfileRuntime.GameKey, sources, store, System.Threading.CancellationToken.None);
                    store.BuildProfile(profile, System.Threading.CancellationToken.None);
                    var activation = new TCAMultiplayer.Compatibility.ModActivation { Profile = profile.Hash, Token = Guid.NewGuid().ToString("N"),
                        Game = profile.Game, CreatedUtc = DateTime.UtcNow, ParentPid = int.MaxValue, ParentStarted = 0 };
                    File.WriteAllText(Path.Combine(store.Root, "activation.json"), JsonConvert.SerializeObject(activation));
                    return new { profile = profile.Hash, token = activation.Token, store = store.Root };
                case "mod_sync_status":
                    var sync = Read(_runner, "_modManifest") as TCAMultiplayer.Compatibility.ModManifestCollector;
                    return new { status = sync?.Status, syncing = sync?.IsSyncInProgress, prepared = sync?.PreparedProfile,
                        canSync = sync?.CurrentReview?.CanSync, review = sync?.CurrentReview?.Reason, sent = sync?.ContentBytesSent,
                        received = sync?.ContentBytesReceived, session = session?.SessionId,
                        players = session?.Players.Values.Select(p => new { id = p.PeerId, verified = p.IsModsVerified }).ToArray() };
                case "mod_sync_start":
                    (Read(_runner, "_modManifest") as TCAMultiplayer.Compatibility.ModManifestCollector)?.RequestSyncFromHost(); return "requested";
                case "mod_sync_cancel":
                    (Read(_runner, "_modManifest") as TCAMultiplayer.Compatibility.ModManifestCollector)?.CancelSync(); return "cancelled";
                case "mod_sync_restart":
                    var prepared = Read(_runner, "_modManifest") as TCAMultiplayer.Compatibility.ModManifestCollector;
                    File.Delete(Path.Combine(_directory, "command.json"));
                    var intent = new TCAMultiplayer.Compatibility.ModJoinIntent { Address = connection.JoinAddress, Port = connection.JoinPort,
                        Transport = "DirectIP", Session = session.SessionId, Manifest = prepared.PreparedProfile };
                    if (!TCAMultiplayer.Compatibility.ModProfileRuntime.RestartWith(prepared.PreparedProfile, intent, out var restartError)) throw new InvalidOperationException(restartError);
                    return "restarting";
                case "mod_profile_normal":
                    File.Delete(Path.Combine(_directory, "command.json"));
                    if (!TCAMultiplayer.Compatibility.ModProfileRuntime.RestartWith(null, null, out var normalError)) throw new InvalidOperationException(normalError);
                    return "restarting normally";
                case "hold":
                    StopControlledMotion();
                    _holdAircraft = _holdPhysics = (bool)command["enabled"];
                    if (UniAircraft.Player != null) UniAircraft.Player.Rigidbody.constraints = _holdAircraft ? RigidbodyConstraints.FreezeAll : RigidbodyConstraints.None;
                    break;
                case "catalog": return LoadoutHelper.GetLoadoutNamesForAircraft((string)command["aircraft"] ?? "AV8B");
                case "open_rearm":
                    var flight = Falcon.Game2.FlightGame.Instance;
                    if (flight == null || !flight.GetIsRearmAllowed()) throw new InvalidOperationException("Native game does not currently permit runway rearm");
                    AccessTools.Method(typeof(Falcon.Game2.FlightGame), "StartRearmRefuelMenu").Invoke(flight, null);
                    break;
                case "combat_preferences":
                    // Exercise native preference application without saving or changing the user's stored settings.
                    var settings = Falcon.Game2.GameSettings.Gameplay;
                    string ammoMode = (string)command["mode"] ?? "Unlimited";
                    if (ammoMode != "Unlimited" && ammoMode != "X3") throw new ArgumentException("Unsupported test preference");
                    var names = new[] { "GunAmmo3", "CountermeasureCount", "Damage2" };
                    var fields = names.Select(n => settings.GetType().GetField(n)).ToArray();
                    if (fields.Any(f => f == null)) throw new InvalidOperationException("Native combat preference fields missing");
                    var saved = fields.Select(f => f.GetValue(settings)).ToArray();
                    try
                    {
                        for (int i = 0; i < fields.Length; i++) fields[i].SetValue(settings, Enum.Parse(fields[i].FieldType, i == 2 ? "Disabled" : ammoMode));
                        UniAircraft.Player.ApplyGameplaySettings();
                        UniAircraft.Player.Stores.LoadLoadout(UniAircraft.Player.Stores.LastLoadoutName);
                    }
                    finally { for (int i = 0; i < fields.Length; i++) fields[i].SetValue(settings, saved[i]); }
                    break;
                case "map_objects":
                    var map = Read(Read(_runner, "_world"), "_mapBodies") as IDictionary;
                    if (map == null) throw new InvalidOperationException("World map registry unavailable");
                    var mapEntries = new List<object>();
                    foreach (DictionaryEntry entry in map)
                    {
                        var native = Read(entry.Value, "Native") as Damageable;
                        double mapX = 0, mapY = 0, mapZ = 0;
                        if (native != null) ((FloatingOriginService)Read(_runner, "_originService")).LocalToAbsolute(
                            native.transform.root.position, out mapX, out mapY, out mapZ);
                        mapEntries.Add(new { key = entry.Key, name = native != null ? PathOf(native.transform) : null,
                            hp = native != null ? (int?)native.HitPoints : null, destroyed = native == null || native.IsDestroyed,
                            position = new[] { mapX, mapY, mapZ } });
                    }
                    return mapEntries;
                case "map_damage":
                    if (!session.IsHost) throw new InvalidOperationException("Only the test host may damage the canonical map");
                    var bodies = (IDictionary)Read(Read(_runner, "_world"), "_mapBodies");
                    var damageable = Read(bodies[(string)command["key"]], "Native") as Damageable;
                    if (damageable == null) throw new InvalidOperationException("Map object absent");
                    damageable.ApplyDebugDamage(Math.Max(1, Math.Min(100000, (int)command["amount"])));
                    break;
                case "craters":
                    var pool = Read(Falcon.World.WorldCraters2.Instance, "Craters");
                    var matrices = (Matrix4x4[])Read(pool, "Matrices");
                    int active = (int)Read(pool, "NumActiveMeshes");
                    var craterPositions = new List<object>();
                    var service = (FloatingOriginService)Read(_runner, "_originService");
                    for (int i = 0; i < active; i++)
                    {
                        service.LocalToAbsolute(matrices[i].GetColumn(3), out double x, out double y, out double z);
                        craterPositions.Add(new { slot = i, x,y,z, scale = new[] { matrices[i].lossyScale.x, matrices[i].lossyScale.y, matrices[i].lossyScale.z } });
                    }
                    return new { active, next = Read(pool, "NextMeshIndex"), craters = craterPositions };
                case "spawn_craters":
                    if (!session.IsHost) throw new InvalidOperationException("Only the test host creates canonical craters");
                    int craterCount = (int?)command["count"] ?? 1;
                    if (craterCount < 1 || craterCount > 1100) throw new ArgumentOutOfRangeException("count");
                    for (int i = 0; i < craterCount; i++) Falcon.World.WorldCraters2.Instance.SpawnCrater(
                        UniAircraft.Player.transform.position + Vector3.right * (i % 32) * 4,
                        Falcon.World.CraterSize.Small, true);
                    break;
                case "start": lobby.StartGame(); break;
                case "join_mission": lobby.JoinRunningMission(); break;
                case "cancel_join": lobby.CancelMissionJoin(); break;
                case "allow_mid_join": lobby.SetAllowMidSessionJoin((bool)command["enabled"]); break;
                case "reconnect": connection.Reconnect(); break;
                case "return": lobby.ReturnToLobby(); break;
                case "replay": lobby.PrepareReplay(); break;
                case "retry_campaign": lobby.RetryCampaignMission(); break;
                case "next_mission": lobby.PrepareNextCampaignMission(); break;
                case "set_campaign_counts":
                {
                    if (!session.IsHost) throw new InvalidOperationException("Host only");
                    var campMgr = Read(_runner, "_campaignPvE") as CampaignPvEManager;
                    var rt = campMgr?.Runtime ?? throw new InvalidOperationException("Campaign runtime unavailable");
                    if (command["pilots"] != null) rt.PilotsAvailable = (int)command["pilots"];
                    if (command["ticketsRed"] != null) rt.TicketsRed = (int)command["ticketsRed"];
                    if (command["ticketsBlue"] != null) rt.TicketsBlue = (int)command["ticketsBlue"];
                    AccessTools.Method(typeof(CampaignPvEManager), "BroadcastSnapshot")?.Invoke(campMgr, new object[] { true });
                    return new { pilots = rt.PilotsAvailable, ticketsRed = rt.TicketsRed, ticketsBlue = rt.TicketsBlue };
                }
                case "scores":
                    var scores = (ScoreTracker)Read(_runner, "_scoreTracker");
                    return new {
                        players = session.Players.Values.OrderBy(p => p.PeerId).Select(p => new { p.PeerId, p.PlayerName, p.Team, p.Kills, p.Deaths, p.Assists, p.Points, p.LifeId, p.IsAlive }).ToArray(),
                        teams = Enumerable.Range(1, 4).Select(t => scores.GetTeamKills((TCAMultiplayer.Core.MultiplayerTeam)t)).ToArray(),
                        teamPoints = Enumerable.Range(1, 4).Select(t => scores.GetTeamPoints((TCAMultiplayer.Core.MultiplayerTeam)t)).ToArray(),
                        feedCount = scores.KillFeed.Count,
                        feed = scores.KillFeed.Select(e => new { e.KillerId, e.VictimId, e.KillerName, e.VictimName, e.WeaponName, e.PointsDelta, e.VictimPointsDelta, e.IsPointEvent, e.Message }).ToArray()
                    };
                case "scoreboard_ui":
                {
                    bool open = (bool?)command["open"] ?? false;
                    TCAMultiplayer.UI.ScoreboardHUD.ForceShowScoreboard = open ? (Func<bool>)(() => true) : null;
                    return new { open };
                }
                case "points_trigger":
                    return ExecutePointsTrigger(session, command);
                case "ui_showcase":
                    return ExecuteUiShowcase(session, lobby, connection, command);
                case "network_status":
                    return new { status = connection.StatusMessage, connected = connection.IsConnected, transport = connection.Transport.GetType().Name,
                        timeout = connection.Config.TimeoutSeconds, grace = connection.Config.ReconnectGraceSeconds,
                        reliable = connection.GetReliabilityStats(), quality = connection.GetNetworkQuality(),
                        admissionCount = (Read(connection, "_peerByWire") as IDictionary)?.Count };
                case "test_metrics":
                    var testWorld = Read(_runner, "_world");
                    return new { managedBytes = GC.GetTotalMemory(false), collections = GC.CollectionCount(0),
                        gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2),
                        aircraft = Object.FindObjectsByType<UniAircraft>(FindObjectsSortMode.None).Length,
                        gameObjects = Object.FindObjectsByType<Transform>(FindObjectsSortMode.None).Length,
                        activeRadars = Radar.ActiveRadars?.Count ?? 0,
                        flares = Object.FindObjectsByType<Flare>(FindObjectsSortMode.None).Length,
                        chaff = Object.FindObjectsByType<Chaff>(FindObjectsSortMode.None).Length,
                        munitions = Falcon.Stores.Munition.LaunchedMunitions.Count,
                        views = (Read(testWorld, "_views") as IDictionary)?.Count,
                        targets = (Read(testWorld, "_targets") as IDictionary)?.Count,
                        records = Read(Read(testWorld, "World"), "Objects") is IDictionary tracked ? tracked.Count : 0,
                        elapsed = Time.realtimeSinceStartup };
                case "campaign_missions": return lobby.GetCampaignMissions();
                case "mission_select":
                    lobby.SetCampaignMission(lobby.GetCampaignMissions().First(m => m.ArenaMissionName == (string)command["arena"]).Selection); break;
                case "disconnect": connection.Disconnect(); break;
                case "join": connection.JoinSession("127.0.0.1", (int?)command["port"] ?? 17843); break;
                case "host": connection.HostSession("Native verification", (int?)command["port"] ?? 17843); break;
                case "ready": if (!session.GetLocalPlayer().IsReady) lobby.ToggleReady(); break;
                case "team": lobby.SetLocalTeam((TCAMultiplayer.Core.MultiplayerTeam)(int)command["team"]); break;
                case "respawn": ((RespawnManager)Read(_runner, "_respawnManager")).RequestRespawn(); break;
                case "eject": UniAircraft.Player.EjectPilots(); break;
                case "campaign_runtime":
                    var runtime = Read(_runner, "_campaignPvE") as CampaignPvEManager;
                    if (runtime?.Runtime == null) throw new InvalidOperationException("Campaign runtime unavailable");
                    return AccessTools.Method(typeof(CampaignPvEManager), "BuildSnapshot").Invoke(runtime, null);
                case "campaign_hit":
                case "delete_campaign_replica":
                    var entities = (CampaignEntityStateManager)Read(_runner, "_campaignEntities");
                    var campaignTarget = entities.GetTarget((uint)command["entity"]);
                    if (session.IsHost && action == "campaign_hit")
                    {
                        var campaignWorld = Read(_runner, "_world");
                        var entityIds = Read(campaignWorld, "_campaignObjects") as IDictionary;
                        var worldTargets = Read(campaignWorld, "_targets") as IDictionary;
                        uint requestedEntity = (uint)command["entity"];
                        campaignTarget = entityIds != null && entityIds.Contains(requestedEntity)
                            && worldTargets != null && worldTargets.Contains(entityIds[requestedEntity])
                            ? worldTargets[entityIds[requestedEntity]] as Target : null;
                    }
                    if (campaignTarget == null) throw new InvalidOperationException("Campaign entity absent");
                    Component campaignBody = campaignTarget.GetComponentInParent<UniAircraft>();
                    if (campaignBody == null) campaignBody = campaignTarget.GetComponentInParent<JVehicle2>();
                    if (campaignBody == null) throw new InvalidOperationException("Campaign native body absent");
                    if (action == "campaign_hit")
                    {
                        if (!session.IsHost) throw new InvalidOperationException("Native campaign damage belongs to host");
                        foreach (var d in campaignBody.GetComponentsInChildren<Damageable>(true))
                            if (d != null && !d.IsDestroyed) d.ApplyDebugDamage((int?)command["amount"] ?? 5);
                    }
                    else
                    {
                        if (session.IsHost) throw new InvalidOperationException("Delete only a client campaign replica");
                        Object.Destroy(campaignBody.gameObject);
                    }
                    break;
                case "end_sortie":
                    AccessTools.Method(typeof(PluginRunner), "RequestEndLocalSortie").Invoke(_runner, null); break;
                case "selection":
                    if (command["map"] != null) lobby.SetMap((string)command["map"]);
                    if (command["mode"] != null) lobby.SetGameMode((MultiplayerGameMode)(int)command["mode"]);
                    if (command["spawn"] != null) lobby.SetSpawnType((LobbySpawnType)(int)command["spawn"]);
                    if (command["aircraft"] != null) lobby.SetAircraft((string)command["aircraft"]);
                    if (command["loadout"] != null) lobby.SetLoadout((string)command["loadout"]);
                    if (command["airfield"] != null) lobby.SetAirfield((string)command["airfield"]);
                    break;
                case "buttons":
                    return Resources.FindObjectsOfTypeAll<Button>().Where(b => b.gameObject.activeInHierarchy)
                        .Select(b => new { id = b.GetInstanceID(), path = PathOf(b.transform), enabled = b.interactable,
                            text = string.Join(" ", b.GetComponentsInChildren<TMPro.TMP_Text>(true).Select(t => t.text)) }).ToArray();
                case "click":
                    var button = Resources.FindObjectsOfTypeAll<Button>().Single(b => b.GetInstanceID() == (int)command["target"]);
                    if (!button.gameObject.activeInHierarchy || !button.interactable) throw new InvalidOperationException("Button unavailable");
                    button.onClick.Invoke(); break;
                case "damage":
                    var aircraft = Aircraft(session, (ulong?)command["peer"] ?? session.LocalPeerId);
                    if (aircraft == null) throw new InvalidOperationException("Aircraft absent");
                    aircraft.Damage.ApplyDebugDamage(Math.Max(1, Math.Min(100000, (int)command["amount"])));
                    break;
                case "hit":
                    if (!session.IsHost) throw new InvalidOperationException("Controlled canonical hits run on the test host only");
                    var victim = Aircraft(session, (ulong)command["peer"]);
                    var attacker = Aircraft(session, (ulong)command["source"]);
                    if (victim == null || attacker == null) throw new InvalidOperationException("Hit participant absent");
                    victim.Damage.ApplyDamageFromImpact(new DamageSource(Math.Max(1, Math.Min(100000, (int)command["amount"])),
                        int.MaxValue, 0, 0, attacker.Target, null, victim.transform.position, true, "Probe cannon"));
                    break;
                case "part":
                    var target = Aircraft(session, (ulong?)command["peer"] ?? session.LocalPeerId);
                    var wings = target.GetComponentsInChildren<WingDamage>(true);
                    wings[(int)command["index"]].DestroyWingWithDamage(); break;
                case "countermeasure":
                    if ((string)command["kind"] == "chaff") UniAircraft.Player.Countermeasures.FireChaff();
                    else UniAircraft.Player.Countermeasures.FireFlare();
                    break;
                case "gun":
                    float seconds = (float?)command["seconds"] ?? .5f;
                    if (seconds <= 0 || seconds > 5) throw new ArgumentOutOfRangeException("seconds");
                    _gunUntil = Time.unscaledTime + seconds; break;
                case "track_aim":
                {
                    _trackAimEnabled = (bool?)command["enabled"] ?? false;
                    if (_trackAimEnabled)
                    {
                        if (!_holdAircraft) throw new InvalidOperationException("track_aim requires held test aircraft");
                        _trackAimTarget = (ulong)command["target"];
                        _trackAimLead = (bool?)command["lead"] ?? true;
                        _trackAimBallisticDrop = (bool?)command["ballisticDrop"] ?? true;
                        _trackAimMissMeters = (float?)command["missMeters"] ?? 0f;
                        ApplyTrackAim(UniAircraft.Player);
                    }
                    return new
                    {
                        enabled = _trackAimEnabled,
                        target = _trackAimTarget,
                        lead = _trackAimLead,
                        ballisticDrop = _trackAimBallisticDrop,
                        missMeters = _trackAimMissMeters
                    };
                }
                case "aim_at":
                    if (!_holdAircraft) throw new InvalidOperationException("Controlled aim requires held test aircraft");
                    var shooter = UniAircraft.Player;
                    var aimTarget = Aircraft(session, (ulong)command["target"]);
                    float distance = (float?)command["distance"] ?? 100;
                    if (shooter == null || aimTarget == null || shooter == aimTarget || distance < 50 || distance > 8000)
                        throw new InvalidOperationException("Invalid controlled shot setup");
                    var firePoint = shooter.FireControl.Gun.Barrels[0].FirePoint;
                    Vector3 flatDir = aimTarget.transform.forward;
                    if (flatDir.sqrMagnitude < 1e-4f) flatDir = Vector3.forward;
                    else flatDir.Normalize();
                    Vector3 desiredPos = aimTarget.transform.position - flatDir * distance;
                    Vector3 aimPoint = aimTarget.transform.position;
                    if ((bool?)command["ballisticDrop"] == true && shooter.FireControl?.Gun != null)
                    {
                        var gun = shooter.FireControl.Gun;
                        float mv = gun.GunData?.Gun?.MuzzleVelocity ?? 1300f;
                        var belt = gun.AmmoBelt;
                        var beltData = Read(belt, "Data") as List<BulletData>;
                        int beltIdx = (int?)Read(belt, "Index") ?? 0;
                        BulletData nextRound = (beltData != null && beltData.Count > 0)
                            ? beltData[Math.Abs(beltIdx) % beltData.Count]
                            : Falcon.GameDataBullets.GetByName(gun.GunData?.Bullet);
                        float grav = nextRound?.Gravity ?? 2.5f;
                        float flightSec = distance / Math.Max(100f, mv);
                        float dropM = 0.5f * grav * Mathf.Abs(Physics.gravity.y) * flightSec * flightSec;
                        aimPoint += Vector3.up * dropM;
                    }
                    Vector3 shotDirection = (aimPoint - desiredPos).normalized;
                    shooter.transform.rotation = Quaternion.FromToRotation(firePoint.forward, shotDirection) * shooter.transform.rotation;
                    shooter.transform.position += desiredPos - firePoint.position;
                    if ((bool?)command["preserveVelocity"] != true)
                    {
                        shooter.Rigidbody.velocity = Vector3.zero;
                        shooter.Rigidbody.angularVelocity = Vector3.zero;
                    }
                    Physics.SyncTransforms();
                    return new { distance, aimElevationDeg = Math.Round(Vector3.Angle(flatDir, shotDirection), 3) };
                case "aim_at_entity":
                {
                    if (!_holdAircraft) throw new InvalidOperationException("Controlled aim requires held test aircraft");
                    var entShooter = UniAircraft.Player;
                    uint entId = (uint)(long)command["entity"];
                    var campaignMgr = Read(_runner, "_campaignEntities");
                    Component entNative = null;
                    foreach (string tbl in new[] { "_hostVehicles", "_clientVehicles", "_hostAircraft", "_clientAircraft" })
                    {
                        if (Read(campaignMgr, tbl) is IDictionary dict)
                            foreach (DictionaryEntry de in dict)
                                if (Convert.ToUInt32(Read(de.Value, "EntityId")) == entId)
                                {
                                    entNative = Read(de.Value, "Vehicle") as Component ?? Read(de.Value, "Aircraft") as Component;
                                    break;
                                }
                        if (entNative != null) break;
                    }
                    if (entShooter == null || entNative == null)
                        throw new InvalidOperationException("Entity or local aircraft unavailable: " + entId);
                    float backDist = (float?)command["backDistance"] ?? 0f;
                    float altOff = (float?)command["altitudeOffset"] ?? 180f;
                    bool aimGun = (bool?)command["aimGun"] ?? false;
                    float pitchDown = (float?)command["pitchDownDeg"] ?? 0f;
                    float leadSeconds = (float?)command["leadSeconds"] ?? 0f;
                    Vector3 tgtVel = entNative.GetComponentInChildren<Target>()?.Velocity ?? Vector3.zero;
                    Vector3 tgtPos = entNative.transform.position + tgtVel * leadSeconds;
                    Vector3 entDesiredPos = tgtPos + new Vector3(0f, altOff, -backDist);
                    if (altOff > 30f && entShooter.LandingGear != null && entShooter.LandingGear.IsGearLowered)
                        entShooter.LandingGear.ForceGearLowered(false);
                    if (aimGun && entShooter.FireControl?.Gun?.Barrels != null && entShooter.FireControl.Gun.Barrels.Count > 0)
                    {
                        var fp = entShooter.FireControl.Gun.Barrels[0].FirePoint;
                        var g = entShooter.FireControl.Gun;
                        float mv = g.GunData?.Gun?.MuzzleVelocity ?? 1300f;
                        Vector3 aimPt = entNative.transform.position + Vector3.up * 1.2f;
                        float slantDist = Vector3.Distance(entDesiredPos, aimPt);
                        float flightSec = slantDist / Math.Max(100f, mv);
                        aimPt += tgtVel * flightSec;
                        if ((bool?)command["ballisticDrop"] == true)
                        {
                            var bBelt = g.AmmoBelt;
                            var bData = Read(bBelt, "Data") as List<BulletData>;
                            int bIdx = (int?)Read(bBelt, "Index") ?? 0;
                            BulletData nr = (bData != null && bData.Count > 0)
                                ? bData[Math.Abs(bIdx) % bData.Count]
                                : Falcon.GameDataBullets.GetByName(g.GunData?.Bullet);
                            float grav = nr?.Gravity ?? 2.5f;
                            aimPt += Vector3.up * (0.5f * grav * Mathf.Abs(Physics.gravity.y) * flightSec * flightSec);
                        }
                        Vector3 dir = (aimPt - entDesiredPos).normalized;
                        entShooter.transform.rotation = Quaternion.FromToRotation(fp.forward, dir) * entShooter.transform.rotation;
                        entShooter.transform.position += entDesiredPos - fp.position;
                    }
                    else
                    {
                        entShooter.transform.position = entDesiredPos;
                        entShooter.transform.rotation = Quaternion.Euler(pitchDown, 0f, 0f);
                    }
                    if (command["velocity"] != null)
                        entShooter.Rigidbody.velocity = Vector(command["velocity"], 300);
                    else if ((bool?)command["preserveVelocity"] != true)
                        entShooter.Rigidbody.velocity = Vector3.zero;
                    entShooter.Rigidbody.angularVelocity = Vector3.zero;
                    Physics.SyncTransforms();
                    var origSvc = Read(_runner, "_originService") as FloatingOriginService;
                    double ax = 0, ay = 0, az = 0;
                    origSvc?.LocalToAbsolute(entShooter.transform.position, out ax, out ay, out az);
                    return new { entity = entId, shooterWorldPos = new[] { Math.Round(ax, 2), Math.Round(ay, 2), Math.Round(az, 2) }, slantDist = Math.Round(Vector3.Distance(entShooter.transform.position, tgtPos), 1) };
                }
                case "select_weapon":
                {
                    var fc = UniAircraft.Player.FireControl;
                    fc.SwitchToCombatMode();
                    string wantedWep = (string)command["weapon"];
                    if (wantedWep != null)
                    {
                        for (int step = 0; step < 32 && fc.GetActiveWeapon()?.Data.Name != wantedWep; step++) fc.SelectNextWeapon();
                        if (fc.GetActiveWeapon()?.Data.Name != wantedWep) throw new InvalidOperationException("Weapon unavailable: " + wantedWep);
                    }
                    var wep = fc.GetActiveWeapon();
                    // Native UniAircraft.FixedUpdate syncs Radar.LockedTarget onto the active weapon;
                    // mirror that here when hold=True suspends FixedUpdate.
                    if (wep != null && UniAircraft.Player?.Radar != null)
                        wep.SetTarget(UniAircraft.Player.Radar.IsLocked ? UniAircraft.Player.Radar.LockedTarget : null);
                    ulong targetPeer = 0;
                    if (wep?.Target != null)
                        foreach (var p in session.Players.Values)
                            if (Aircraft(session, p.PeerId)?.Target == wep.Target) targetPeer = p.PeerId;
                    float maxLock = (wep != null && wep.HasSeeker && wep.Target != null) ? wep.Seeker.GetMaxLockDistance(wep.Target) : 0f;
                    bool trackable = wep != null && wep.GetIsTargetTrackable();
                    return new { weapon = wep?.Data?.Name, count = fc.GetSelectedLoadedWeaponCount(true), targetPeer, hasSeeker = wep?.HasSeeker ?? false, isTrackable = trackable, maxLockDist = Math.Round(maxLock, 1) };
                }
                case "missile_status":
                {
                    var mOrigin = Read(_runner, "_originService") as FloatingOriginService;
                    var launched = new List<object>();
                    foreach (var m in Falcon.Stores.Munition.LaunchedMunitions)
                    {
                        if (m == null) continue;
                        ulong ownPeer = 0, tgtPeer = 0;
                        foreach (var p in session.Players.Values)
                        {
                            var ac = Aircraft(session, p.PeerId);
                            if (ac?.Target == m.Ownship) ownPeer = p.PeerId;
                            if (ac?.Target == m.Target) tgtPeer = p.PeerId;
                        }
                        double wx = 0, wy = 0, wz = 0;
                        mOrigin?.LocalToAbsolute(m.GetUnityPosition(), out wx, out wy, out wz);
                        float distTgt = m.Target != null ? Vector3.Distance(m.GetUnityPosition(), m.Target.Position) : -1f;
                        launched.Add(new {
                            name = m.Data?.Name,
                            age = Math.Round(m.SecondsSinceLaunch, 3),
                            hasExploded = m.HasExploded,
                            hasSeeker = m.HasSeeker,
                            isTracking = m.HasSeeker && m.Seeker.IsTracking,
                            isSpoofed = m.HasSeeker && m.Seeker.IsSpoofed,
                            flareSaturation = m.HasSeeker ? Math.Round(m.Seeker.FlareSaturation, 3) : 0.0,
                            ownshipPeer = ownPeer,
                            targetPeer = tgtPeer,
                            worldPos = new[] { Math.Round(wx, 2), Math.Round(wy, 2), Math.Round(wz, 2) },
                            speed = Math.Round(m.GetVelocity().magnitude, 1),
                            distToTarget = Math.Round(distTgt, 1)
                        });
                    }
                    var localAc = UniAircraft.Player;
                    var tw = localAc?.ThreatWarning;
                    bool hasIncoming = tw != null && tw.HasAnyMissilesIncoming();
                    var sigs = session.Players.Values.Select(p => {
                        var ac = Aircraft(session, p.PeerId);
                        var sig = ac?.Target?.Signature;
                        return new {
                            peer = p.PeerId,
                            engineRunning = sig?.IsEngineRunning ?? false,
                            throttle = sig != null ? Math.Round(sig.EngineThrottle, 2) : 0.0,
                            afterburning = sig?.IsEngineAfterburning ?? false,
                            radarEmitting = sig?.IsRadarEmitting ?? false,
                            irFront = sig != null ? Math.Round(sig.GetInfrared(0f), 2) : 0.0,
                            irRear = sig != null ? Math.Round(sig.GetInfrared(180f), 2) : 0.0
                        };
                    }).ToArray();
                    var samSites = new List<object>();
                    var campForSam = Read(_runner, "_campaignEntities");
                    foreach (string tbl in new[] { "_hostVehicles", "_clientVehicles" })
                        if (Read(campForSam, tbl) is IDictionary vdict)
                            foreach (DictionaryEntry de in vdict)
                            {
                                var veh = Read(de.Value, "Vehicle") as JVehicle2;
                                if (veh == null) continue;
                                var turrets = veh.Turrets;
                                if (turrets == null || turrets.Count == 0) continue;
                                bool hasRadar = false, radarActive = false;
                                ulong radarPeer = 0;
                                int activeSamMissiles = 0, launcherMissiles = 0;
                                string mode = "";
                                foreach (var t in turrets)
                                {
                                    if (t == null) continue;
                                    mode = t.Mode.ToString();
                                    if (t.Launcher != null) launcherMissiles += t.Launcher.GetRemainingMissileCount();
                                    var tgtLogic = t.TargetingOverride ?? t.Targeting;
                                    if (tgtLogic is Turret2TargetingRadar tr)
                                    {
                                        hasRadar = true;
                                        var rdr = Read(tr, "Radar") as Radar;
                                        if (rdr != null)
                                        {
                                            if (rdr.IsActive) radarActive = true;
                                            if (rdr.LockedTarget != null)
                                                foreach (var p in session.Players.Values)
                                                    if (Aircraft(session, p.PeerId)?.Target == rdr.LockedTarget) radarPeer = p.PeerId;
                                        }
                                    }
                                }
                                if (Read(veh, "Radars") is IEnumerable<Radar> vehRadars)
                                    foreach (var rdr in vehRadars)
                                    {
                                        if (rdr == null) continue;
                                        hasRadar = true;
                                        if (rdr.IsActive) radarActive = true;
                                        if (rdr.LockedTarget != null)
                                            foreach (var p in session.Players.Values)
                                                if (Aircraft(session, p.PeerId)?.Target == rdr.LockedTarget) radarPeer = p.PeerId;
                                    }
                                if (!hasRadar && launcherMissiles == 0) continue;
                                double sx2 = 0, sy2 = 0, sz2 = 0;
                                mOrigin?.LocalToAbsolute(veh.transform.position, out sx2, out sy2, out sz2);
                                var tgt = veh.GetComponentInChildren<Target>();
                                samSites.Add(new {
                                    entity = Read(de.Value, "EntityId"),
                                    archetype = Read(de.Value, "DataName"),
                                    coalition = tgt?.Coalition.ToString(),
                                    destroyed = veh.Damage?.IsDestroyed ?? false,
                                    hp = veh.Damage?.HitPoints ?? 0,
                                    mode, hasRadar, radarActive, radarTargetPeer = radarPeer,
                                    activeMissiles = activeSamMissiles, launcherMissiles,
                                    worldPos = new[] { Math.Round(sx2, 2), Math.Round(sy2, 2), Math.Round(sz2, 2) }
                                });
                            }
                    var aiAircraft = new List<object>();
                    foreach (string tbl in new[] { "_hostAircraft", "_clientAircraft" })
                        if (Read(campForSam, tbl) is IDictionary adict)
                            foreach (DictionaryEntry de in adict)
                            {
                                var ac = (Read(de.Value, "Aircraft") as UniAircraft)
                                    ?? (Read(de.Value, "Rigidbody") as Rigidbody)?.GetComponent<UniAircraft>();
                                if (ac == null) continue;
                                ulong rdrPeer = 0;
                                if (ac.Radar?.LockedTarget != null)
                                    foreach (var p in session.Players.Values)
                                        if (Aircraft(session, p.PeerId)?.Target == ac.Radar.LockedTarget) rdrPeer = p.PeerId;
                                double ax2 = 0, ay2 = 0, az2 = 0;
                                mOrigin?.LocalToAbsolute(ac.transform.position, out ax2, out ay2, out az2);
                                var fwd = ac.transform.forward;
                                var tgt = ac.GetComponentInChildren<Target>();
                                aiAircraft.Add(new {
                                    entity = Read(de.Value, "EntityId"),
                                    archetype = Read(de.Value, "DataName"),
                                    coalition = tgt?.Coalition.ToString(),
                                    destroyed = ac.Damage?.IsDestroyed ?? false,
                                    hp = ac.Damage?.HitPoints ?? 0,
                                    radarActive = ac.Radar?.IsActive ?? false,
                                    radarTargetPeer = rdrPeer,
                                    flares = ac.Countermeasures?.GetFlareCount() ?? -1,
                                    chaff = ac.Countermeasures?.GetChaffAmmo() ?? -1,
                                    worldPos = new[] { Math.Round(ax2, 2), Math.Round(ay2, 2), Math.Round(az2, 2) },
                                    forward = new[] { Math.Round(fwd.x, 3), Math.Round(fwd.y, 3), Math.Round(fwd.z, 3) }
                                });
                            }
                    return new {
                        launched,
                        hasIncomingMissiles = hasIncoming,
                        lockedThreats = tw?.GetNumberOfLockedThreats() ?? 0,
                        activeRadars = Radar.ActiveRadars?.Count ?? 0,
                        activeFlares = Object.FindObjectsByType<Flare>(FindObjectsSortMode.None).Length,
                        activeChaff = Object.FindObjectsByType<Chaff>(FindObjectsSortMode.None).Length,
                        activeBomblets = Object.FindObjectsByType<Falcon.Stores.Bomblet>(FindObjectsSortMode.None).Count(b => b != null && b.IsLaunched && b.gameObject.activeInHierarchy),
                        spoofEvents = _spoofEventCount,
                        signatures = sigs,
                        samSites,
                        aiAircraft
                    };
                }
                case "ai_fighter_action":
                {
                    if (!session.IsHost) throw new InvalidOperationException("Host only");
                    uint entityId = (uint)command["entity"];
                    string op = (string)command["op"] ?? "";
                    var campObj = Read(_runner, "_campaignEntities");
                    UniAircraft ai = null;
                    if (Read(campObj, "_hostAircraft") is IDictionary hdict)
                        foreach (DictionaryEntry de in hdict)
                            if ((uint)Read(de.Value, "EntityId") == entityId)
                            {
                                ai = (Read(de.Value, "Aircraft") as UniAircraft)
                                    ?? (Read(de.Value, "Rigidbody") as Rigidbody)?.GetComponent<UniAircraft>();
                                break;
                            }
                    if (ai == null) throw new InvalidOperationException($"Host AI fighter entity {entityId} not found");
                    if (op == "lock_peer")
                    {
                        ulong targetPeer = (ulong)command["peer"];
                        var targetAc = Aircraft(session, targetPeer) ?? throw new InvalidOperationException("Target peer aircraft absent");
                        if (ai.Radar != null)
                        {
                            if (!ai.Radar.IsActive) ai.Radar.SetActive(true);
                            ai.Radar.LockTarget(targetAc.Target, checkAgainstRadar: false);
                        }
                        return new { entity = entityId, radarActive = ai.Radar?.IsActive ?? false, locked = ai.Radar?.LockedTarget == targetAc.Target };
                    }
                    if (op == "unlock")
                    {
                        ai.Radar?.UnlockTarget();
                        return new { entity = entityId, radarActive = ai.Radar?.IsActive ?? false, locked = ai.Radar?.IsLocked ?? false };
                    }
                    if (op == "flare")
                    {
                        int count = Math.Max(1, Math.Min(8, (int?)command["count"] ?? 1));
                        for (int i = 0; i < count; i++) ai.Countermeasures?.FireFlare();
                        return new { entity = entityId, flares = ai.Countermeasures?.GetFlareCount() ?? -1 };
                    }
                    if (op == "chaff")
                    {
                        int count = Math.Max(1, Math.Min(8, (int?)command["count"] ?? 1));
                        for (int i = 0; i < count; i++) ai.Countermeasures?.FireChaff();
                        return new { entity = entityId, chaff = ai.Countermeasures?.GetChaffAmmo() ?? -1 };
                    }
                    if (op == "direct_flare")
                    {
                        // Exercises non-launcher Flare.FireFlare capture fallback on Host!
                        var prefab = Resources.Load<Flare>("Countermeasures/_CMFlare");
                        if (prefab == null) throw new InvalidOperationException("_CMFlare prefab missing");
                        var flare = Object.Instantiate(prefab);
                        flare.transform.position = ai.transform.position;
                        flare.FireFlare((ai.Rigidbody != null ? ai.Rigidbody.velocity : Vector3.zero) - ai.transform.up * 30f);
                        return new { entity = entityId, spawned = true };
                    }
                    if (op == "kill")
                    {
                        ulong sourcePeer = (ulong?)command["source"] ?? session.LocalPeerId;
                        var sourceAc = Aircraft(session, sourcePeer);
                        if (ai.Damage != null)
                            ai.Damage.ApplyDamageFromImpact(new DamageSource(100000, int.MaxValue, 0, 0, sourceAc?.Target, null, ai.transform.position, true, "Probe AI kill"));
                        return new { entity = entityId, destroyed = ai.Damage?.IsDestroyed ?? true };
                    }
                    throw new ArgumentException("Unknown ai_fighter_action op: " + op);
                }
                case "bullet_status":
                {
                    var gun = UniAircraft.Player?.FireControl?.Gun;
                    var belt = gun?.AmmoBelt;
                    var beltData = Read(belt, "Data") as List<BulletData>;
                    int beltIdx = (int?)Read(belt, "Index") ?? 0;
                    BulletData nextRound = (beltData != null && beltData.Count > 0)
                        ? beltData[Math.Abs(beltIdx) % beltData.Count]
                        : (gun != null ? Falcon.GameDataBullets.GetByName(gun.GunData?.Bullet) : null);
                    var beltRounds = (beltData ?? new List<BulletData>()).Where(b => b != null).Select(b => new {
                        name = b.Name,
                        ttl = b.TimeToLive,
                        gravity = b.Gravity,
                        explodeOnTimeout = b.ExplodeOnTimeout,
                        impactDmg = b.ImpactDamage,
                        splashDmg = b.SplashDamage
                    }).ToArray();
                    float maxTtl = beltRounds.Length > 0 ? beltRounds.Max(r => r.ttl) : (nextRound?.TimeToLive ?? 2.0f);
                    float minTtl = beltRounds.Length > 0 ? beltRounds.Min(r => r.ttl) : (nextRound?.TimeToLive ?? 1.3f);
                    var activeBullets = Object.FindObjectsByType<Bullet2>(FindObjectsSortMode.None).Where(b => b != null && b.IsActive).ToArray();
                    return new {
                        gun = gun == null ? null : new {
                            name = gun.GunData?.GetDisplayName(),
                            ammo = gun.Ammo,
                            muzzleVelocity = gun.GunData?.Gun?.MuzzleVelocity ?? 0f,
                            fireDelay = gun.GunData?.Gun?.FireDelay ?? 0f,
                            deviation = gun.GunData?.Gun?.Deviation ?? 0f,
                            beltName = belt?.GetName(),
                            nextBullet = nextRound?.Name,
                            nextTtl = nextRound?.TimeToLive ?? 0f,
                            nextGravity = nextRound?.Gravity ?? 0f,
                            nextImpactDmg = nextRound?.ImpactDamage ?? 0,
                            nextSplashDmg = nextRound?.SplashDamage ?? 0,
                            nextExplodeOnTimeout = nextRound?.ExplodeOnTimeout ?? false,
                            maxTtl,
                            minTtl,
                            beltRounds
                        },
                        activeCount = activeBullets.Length,
                        maxFlightTime = activeBullets.Length > 0 ? Math.Round(activeBullets.Max(b => b.FlightTime), 3) : 0.0
                    };
                }
                case "release":
                    var control = UniAircraft.Player.FireControl;
                    control.SwitchToCombatMode();
                    int steps = (int?)command["next"] ?? 0;
                    if (steps < 0 || steps > 32) throw new ArgumentOutOfRangeException("next");
                    for (int step = 0; step < steps; step++) control.SelectNextWeapon();
                    string wanted = (string)command["weapon"];
                    if (wanted != null)
                    {
                        for (int step = 0; step < 32 && control.GetActiveWeapon()?.Data.Name != wanted; step++) control.SelectNextWeapon();
                        if (control.GetActiveWeapon()?.Data.Name != wanted) throw new InvalidOperationException("Weapon unavailable: " + wanted);
                    }
                    var selected = control.GetActiveWeapon();
                    if (selected != null && control.OwnShip?.Radar != null)
                        selected.SetTarget(control.OwnShip.Radar.IsLocked ? control.OwnShip.Radar.LockedTarget : null);
                    int before = control.GetSelectedLoadedWeaponCount(true);
                    var body = control.OwnShip.Rigidbody;
                    var constraints = body.constraints;
                    var savedVelocity = body.velocity;
                    var savedAngular = body.angularVelocity;
                    bool controlledRelease = command["angularVelocity"] != null || command["velocity"] != null;
                    if (controlledRelease && !_holdAircraft) throw new InvalidOperationException("Controlled release requires held local aircraft");
                    object launchSetup = null;
                    try
                    {
                        if (controlledRelease)
                        {
                            // Synchronous native release before another physics step. Do not
                            // spoof the request or change the native launch implementation.
                            body.constraints = RigidbodyConstraints.None;
                            body.velocity = command["velocity"] == null ? Vector3.zero : Vector(command["velocity"], 300);
                            body.angularVelocity = command["angularVelocity"] == null ? Vector3.zero : Vector(command["angularVelocity"], 5);
                        }
                        if (selected != null) launchSetup = new { center = Coordinates(body.velocity), angular = Coordinates(body.angularVelocity),
                            pointVelocity = Coordinates(body.GetPointVelocity(selected.transform.position)),
                            offset = Coordinates(selected.transform.position - body.worldCenterOfMass), station = control.GetSelectedLauncher()?.StationNumber };
                        control.ReleaseWeapon();
                    }
                    finally
                    {
                        if (controlledRelease) { body.constraints = constraints; body.velocity = savedVelocity; body.angularVelocity = savedAngular; }
                    }
                    return new { weapon = selected != null ? selected.Data.Name : null, before,
                        after = control.GetSelectedLoadedWeaponCount(true), launched = selected != null && selected.IsLaunched, setup = launchSetup };
                case "radar":
                    var radar = UniAircraft.Player.Radar;
                    radar.SetActive((bool?)command["active"] ?? true);
                    if (command["target"] == null || command["target"].Type == JTokenType.Null) radar.UnlockTarget();
                    else radar.LockTarget(Aircraft(session, (ulong)command["target"]).Target, false);
                    break;
                case "send_radar":
                    object radarPacket = new RadarLockPacket { LockerId = session.LocalPeerId, TargetId = (ulong)command["target"], IsLocked = (bool?)command["locked"] ?? true };
                    foreach (var field in new Dictionary<string, object> {
                        ["SessionId"] = Read(session, "SessionId") ?? (ulong)0,
                        ["MatchId"] = Read(session, "MatchId") ?? (uint)0,
                        ["LifeId"] = session.GetLocalPlayer().LifeId,
                        ["TargetLifeId"] = (uint)command["targetLife"],
                        ["Sequence"] = (uint?)command["sequence"] ?? 1000000u,
                        ["AircraftStream"] = (uint?)command["stream"] ?? 0u,
                        ["RadarActive"] = (bool?)command["active"] ?? true })
                        radarPacket.GetType().GetField(field.Key)?.SetValue(radarPacket, field.Value);
                    connection.SendReliable(1, PacketSerializer.Serialize(PacketType.RadarLock, PacketSerializer.SerializeRadarLock((RadarLockPacket)radarPacket)));
                    break;
                case "old_epoch_flare":
                    var assembly = typeof(Plugin).Assembly;
                    var inputType = assembly.GetType("TCAMultiplayer.Sync.WorldInput", true);
                    var scopeType = assembly.GetType("TCAMultiplayer.Sync.WorldScope", true);
                    var kindType = assembly.GetType("TCAMultiplayer.Sync.WorldInputKind", true);
                    object input = Activator.CreateInstance(inputType, true);
                    var inputFields = new Dictionary<string, object> {
                        ["Scope"] = Activator.CreateInstance(scopeType, new[] { Read(session, "SessionId"), Read(session, "MatchId") }),
                        ["Life"] = session.GetLocalPlayer().LifeId, ["LoadoutEpoch"] = (uint)command["epoch"],
                        ["Sequence"] = 1000000u, ["Kind"] = Enum.Parse(kindType, "Countermeasure"),
                        ["HostTime"] = ConsistencyHostTime(Read(Read(_runner, "_world"), "_inputs")),
                        ["Payload"] = new byte[] { 1 } };
                    foreach (var field in inputFields) inputType.GetField(field.Key).SetValue(input, field.Value);
                    var inputFrame = (byte[])assembly.GetType("TCAMultiplayer.Protocol.WorldCodec", true)
                        .GetMethod("Input", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Invoke(null, new[] { input });
                    connection.SendReliable(1, inputFrame);
                    break;
                case "delete_replica":
                    ulong peer = (ulong)command["peer"];
                    if (peer == session.LocalPeerId) throw new InvalidOperationException("Only a remote replica may be deleted");
                    var replica = Aircraft(session, peer);
                    if (replica == null) throw new InvalidOperationException("Replica absent");
                    Object.Destroy(replica.gameObject); break;
                case "tamper_hp":
                case "delete_part":
                    ulong alteredPeer = (ulong)command["peer"];
                    if (session.IsHost || alteredPeer == session.LocalPeerId) throw new InvalidOperationException("Only a client replica may be altered");
                    var altered = Aircraft(session, alteredPeer);
                    if (altered == null) throw new InvalidOperationException("Replica absent");
                    if (action == "tamper_hp") altered.Damage.HitPoints = (int)command["hp"];
                    else Object.Destroy(altered.GetComponentsInChildren<WingDamage>(true)[(int)command["index"]].gameObject);
                    break;
                case "delete_projectile":
                    if (session.IsHost) throw new InvalidOperationException("Only a client replica may be deleted");
                    var coordinator = Read(_runner, "_world");
                    var views = Read(coordinator, "_views") as IDictionary;
                    ulong objectId = (ulong)command["object"];
                    if (views == null || !views.Contains(objectId)) throw new InvalidOperationException("World view absent");
                    var view = views[objectId];
                    string kind = Read(Read(view, "Record"), "Kind").ToString();
                    if (kind != "Munition" && kind != "Countermeasure" && kind != "Bomblet") throw new InvalidOperationException("Not a disposable projectile replica");
                    var projectile = Read(view, "Native") as Component;
                    if (projectile == null) throw new InvalidOperationException("Native projectile absent");
                    Object.Destroy(projectile.gameObject); break;
                case "suppress":
                    Suppressed.Clear();
                    foreach (int type in command["types"].Values<int>()) Suppressed.Add(checked((byte)type));
                    return new { types = Suppressed.ToArray(), suppressed = _suppressedCount, layer = "Application dispatch after transport ACK; NOT wire loss" };
                case "quit": Application.Quit(); break;
                default: throw new ArgumentException("Unknown action: " + action);
            }
            return new { accepted = true };
        }

        private UniAircraft Aircraft(GameSession session, ulong peer)
        {
            if (peer == session.LocalPeerId) return UniAircraft.Player;
            return (Read(_runner, "_remoteManager") as RemoteAircraftManager)?.GetAircraft(peer);
        }

        private object Snapshot(GameSession session)
        {
            var scenes = Enumerable.Range(0, SceneManager.sceneCount).Select(i => SceneManager.GetSceneAt(i).name).ToArray();
            var world = Read(Read(_runner, "_world"), "World");
            var records = new List<object>();
            if (Read(world, "Objects") is IEnumerable objects)
                foreach (object pair in objects)
                {
                    var value = Read(pair, "Value");
                    records.Add(new { id = Read(value, "Id"), owner = Read(value, "Owner"), life = Read(value, "Life"),
                        kind = Read(value, "Kind")?.ToString(), version = Read(value, "Version"), archetype = Read(value, "Archetype"),
                        capturedAt = Read(value, "CapturedAt"), actor = ActorState(value) });
                }
            var players = session?.Players.Values.Select(p => new {
                peer = p.PeerId, name = p.PlayerName, life = p.LifeId, epoch = Read(p, "LoadoutEpoch"), alive = p.IsAlive,
                kills = p.Kills, deaths = p.Deaths, assists = p.Assists,
                connected = p.IsConnected, joining = p.IsJoiningMission, participated = p.ParticipatedMatch,
                ready = p.IsReady, loaded = p.IsLoaded, modsVerified = p.IsModsVerified,
                selected = p.SelectedAircraft, loadout = p.SelectedLoadout,
                aircraft = AircraftSnapshot(Aircraft(session, p.PeerId)) }).ToArray();
            var origin = Read(_runner, "_originService") as FloatingOriginService;
            var campaign = Read(_runner, "_campaignEntities");
            var campaignStates = new List<object>();
            foreach (string key in new[] { "_hostVehicles", "_hostAircraft", "_clientVehicles", "_clientAircraft" })
                if (Read(campaign, key) is IDictionary states)
                    foreach (DictionaryEntry item in states)
                    {
                        var native = Read(item.Value, "Vehicle") as Component ?? Read(item.Value, "Aircraft") as Component;
                        var hp = native != null ? native.GetComponentsInChildren<Damageable>(true).Select(d => new { name = d.name, hp = d.HitPoints, dead = d.IsDestroyed }).ToArray() : null;
                        double[] wpos = null;
                        string coal = null;
                        if (native != null && origin != null)
                        {
                            origin.LocalToAbsolute(native.transform.position, out double cx, out double cy, out double cz);
                            wpos = new[] { Math.Round(cx, 2), Math.Round(cy, 2), Math.Round(cz, 2) };
                            coal = native.GetComponentInChildren<Target>()?.Coalition.ToString();
                        }
                        campaignStates.Add(new { table = key, id = Read(item.Value, "EntityId"), archetype = Read(item.Value, "DataName"),
                            coalition = coal, worldPos = wpos,
                            instance = native != null ? native.GetInstanceID() : 0, damage = hp });
                    }
            var transientViews = new List<object>();
            if (Read(Read(_runner, "_world"), "_views") is IDictionary worldViews)
                foreach (DictionaryEntry item in worldViews)
                {
                    var native = Read(item.Value, "Native") as Component;
                    var record = Read(item.Value, "Record");
                    string kind = Read(record, "Kind")?.ToString();
                    if (native == null || (kind != "Munition" && kind != "Bomblet" && kind != "Countermeasure" && kind != "Bullet")) continue;
                    origin.LocalToAbsolute(native.transform.position, out double x, out double y, out double z);
                    transientViews.Add(new { id = item.Key, kind, instance = native.GetInstanceID(), position = new[] { x,y,z }, applied = Read(item.Value, "AppliedVersion") });
                }
            var lobby = Read(_runner, "_lobby") as LobbyManager;
            return new { mission = session?.CampaignMission.CampaignMissionName, joinProgress = session?.JoinProgress, allowMidJoin = session?.AllowMidSessionJoin,
                hostGameInProgress = lobby?.HostGameInProgress, canJoinRunningMission = lobby?.CanJoinRunningMission,
                gameMode = session?.GameMode.ToString(), liveTestDefaultsApplied = Read(_runner, "_liveDefaultsApplied"),
                canReconnect = (Read(_runner, "_connection") as ConnectionManager)?.CanReconnect, utc = DateTime.UtcNow, frame = Time.frameCount, dt = Time.unscaledDeltaTime, scenes, heldForStateTest = _holdAircraft,
                realtime = Time.realtimeSinceStartup, simulationTime = Time.fixedTime, simulationRate = Time.timeScale,
                controlledMotion = _driveMotion, motionDriver = ControlledMotionStatus(),
                radarSequence = Read(Read(_runner, "_radarSync"), "_lockSequence"), requestedFps = _testFrameRate,
                batchMode = Application.isBatchMode, graphics = SystemInfo.graphicsDeviceType.ToString(), audio = AudioStatus(),
                hostTime = ConsistencyHostTime(Read(Read(_runner, "_world"), "_inputs")), transientViews,
                state = session?.StateMachine.CurrentState.ToString(), local = session?.LocalPeerId, host = session?.IsHost,
                session = Read(session, "SessionId"), match = Read(session, "MatchId"), players, records, campaign = campaignStates,
                flares = Object.FindObjectsByType<Flare>(FindObjectsSortMode.None).Length,
                chaff = Object.FindObjectsByType<Chaff>(FindObjectsSortMode.None).Length,
                bullets = Object.FindObjectsByType<Bullet2>(FindObjectsSortMode.None).Count(b => b.IsActive),
                munitions = Falcon.Stores.Munition.LaunchedMunitions.Count, suppressed = _suppressedCount };
        }

        private object AircraftSnapshot(UniAircraft aircraft)
        {
            if (aircraft == null) return null;
            ulong radarPeer = 0;
            var session = Read(_runner, "_activeSession") as GameSession;
            if (aircraft.Radar?.LockedTarget != null && session != null)
                foreach (var player in session.Players.Values)
                    if (Aircraft(session, player.PeerId)?.Target == aircraft.Radar.LockedTarget) radarPeer = player.PeerId;
            var origin = Read(_runner, "_originService") as FloatingOriginService;
            double absoluteX = 0, absoluteY = 0, absoluteZ = 0;
            origin?.LocalToAbsolute(aircraft.transform.position, out absoluteX, out absoluteY, out absoluteZ);
            double bodyX = 0, bodyY = 0, bodyZ = 0;
            origin?.LocalToAbsolute(aircraft.Rigidbody.position, out bodyX, out bodyY, out bodyZ);
            var buffer = Read(aircraft.GetComponent<RemoteAircraftController>(), "_buffer") as InterpolationBuffer;
            return new { instance = aircraft.GetInstanceID(), name = aircraft.name,
                type = aircraft.Data?.Name, belt = BeltSnapshot(aircraft.FireControl?.Gun),
                absolutePosition = new[] { absoluteX, absoluteY, absoluteZ },
                bodyAbsolutePosition = new[] { bodyX, bodyY, bodyZ }, bodyKinematic = aircraft.Rigidbody.isKinematic,
                bodyConstraints = aircraft.Rigidbody.constraints.ToString(), nativeEnabled = aircraft.enabled,
                angularVelocity = Coordinates(aircraft.Rigidbody.angularVelocity),
                fuelKg = aircraft.Fuel?.GetTotalFuelWeightKg(),
                interpolation = buffer == null ? null : new { count = buffer.Count, mode = buffer.LastMode.ToString(),
                    renderTime = buffer.LastRenderTime, rate = buffer.LastRenderClockRate, lead = buffer.LastBufferedLeadSeconds,
                    extrapolation = buffer.LastExtrapolationSeconds, dropped = buffer.DroppedOutOfOrderSamples },
                position = new[] { aircraft.transform.position.x, aircraft.transform.position.y, aircraft.transform.position.z },
                hp = aircraft.Damage?.HitPoints, destroyed = aircraft.Damage?.IsDestroyed,
                gunAmmo = aircraft.FireControl?.Gun?.Ammo,
                gunUsesAmmo = aircraft.FireControl?.Gun?.UseAmmo, countermeasuresUseAmmo = aircraft.Countermeasures?.UseAmmo,
                damageMultiplier = aircraft.Damage?.DifficultyMultiplier,
                throttle = aircraft.FlightControls.ThrottleSafe,
                airfield = aircraft.AtAirfield != null ? aircraft.AtAirfield.name : null,
                canRearm = aircraft == UniAircraft.Player && Falcon.Game2.FlightGame.Instance != null && Falcon.Game2.FlightGame.Instance.GetIsRearmAllowed(),
                radarActive = aircraft.Radar?.IsActive, radarTargetPeer = radarPeer,
                lockedThreats = aircraft.ThreatWarning?.GetNumberOfLockedThreats(),
                weightOnWheels = aircraft.LandingGear.IsWeightOnWheels,
                velocity = new[] { aircraft.Rigidbody.velocity.x, aircraft.Rigidbody.velocity.y, aircraft.Rigidbody.velocity.z },
                stores = aircraft.Stores.StationToLaunchers.Select(p => new { station = p.Key,
                    type = p.Value.PeekNextWeapon()?.Data?.Name ?? p.Value.LoadedWeaponName,
                    count = p.Value.LoadedWeaponCount }).ToArray(),
                flares = aircraft.Countermeasures?.GetFlareCount(), chaff = aircraft.Countermeasures?.GetChaffAmmo(),
                parts = aircraft.GetComponentsInChildren<WingDamage>(true).Select(w => new { path = PathOf(w.transform),
                    model = w.WingModel != null ? w.WingModel.name : null, hp = w.GetComponent<Damageable>()?.HitPoints }).ToArray() };
        }

        private static object Read(object target, string name)
        {
            if (target == null) return null;
            var type = target.GetType();
            return type.GetField(name, Members)?.GetValue(target) ?? type.GetProperty(name, Members)?.GetValue(target, null);
        }

        private static Vector3 Vector(JToken token, float bound)
        {
            var values = token.Values<float>().ToArray();
            if (values.Length != 3 || values.Any(x => float.IsNaN(x) || float.IsInfinity(x) || Math.Abs(x) > bound))
                throw new ArgumentException("Expected three finite bounded vector components");
            return new Vector3(values[0], values[1], values[2]);
        }

        private static object BeltSnapshot(Gun2 gun)
        {
            var belt = gun?.AmmoBelt;
            var data = Read(belt, "Data") as List<BulletData>;
            int cursor = (int?)Read(belt, "Index") ?? -1;
            return belt == null ? null : new { name = belt.GetName(), cursor,
                rounds = data?.Select(b => b.Name).ToArray(), next = data != null && cursor >= 0 && cursor < data.Count ? data[cursor].Name : null };
        }

        private static object ActorState(object record)
        {
            if (Read(record, "Kind")?.ToString() != "Aircraft") return null;
            var actorType = typeof(Plugin).Assembly.GetType("TCAMultiplayer.Protocol.WorldActorState", true);
            var actor = actorType.GetMethod("Deserialize", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Invoke(null, new[] { Read(record, "Payload") });
            if (actor == null) return null;
            return new { alive = Read(actor, "Alive"), epoch = Read(actor, "LoadoutEpoch"), loadout = Read(actor, "Loadout"),
                gunAmmo = Read(actor, "GunAmmo"), flares = Read(actor, "Flares"), chaff = Read(actor, "Chaff"),
                belt = Read(actor, "AmmoBelt"), cursor = Read(actor, "AmmoBeltCursor"), beltOnly = Read(actor, "BeltOnlyEpoch"),
                radarActive = Read(actor, "RadarActive"), radarTarget = Read(actor, "RadarTarget"), motion = Read(actor, "Motion"),
                stores = ((IEnumerable)Read(actor, "Stores")).Cast<object>().Select(s => new { station = Read(s, "Station"),
                    type = Read(s, "Type"), count = Read(s, "Count") }).ToArray() };
        }

        private static string PathOf(Transform transform)
        {
            var path = new List<string>();
            while (transform != null) { path.Add(transform.name + "[" + transform.GetSiblingIndex() + "]"); transform = transform.parent; }
            path.Reverse(); return string.Join("/", path);
        }

        private void Write(string name, object value)
        {
            string path = Path.Combine(_directory, name), temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonConvert.SerializeObject(value, Formatting.Indented));
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }

        private void OnDestroy() { ReleaseModApiProbe(); StopFollowupControls("probe-destroyed"); ShutdownVideoCapture(); ShutdownAgentTelemetry(); ShutdownMotionTrace(); ShutdownRepairTrace(); ShutdownPerformance(); ResetPerformanceWorkload(); Application.logMessageReceived -= CaptureRuntimeFault; Suppressed.Clear(); StopControlledMotion(); _active = null; _harmony?.UnpatchSelf(); }
    }
}
