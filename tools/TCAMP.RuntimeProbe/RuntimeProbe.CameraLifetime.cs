using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Falcon.Game2;
using Falcon.Game2.Cameras;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TCAMultiplayer;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private static Harmony _cameraLifetimeHarmony;
        private static string _cameraLifetimePath;
        private static int _cameraLifetimeEvents;
        private static bool _cameraLifetimeQuitting;
        private static bool _cameraLifetimeEarlyDisposeArmed;
        private readonly List<Component> _cameraLifetimeArrows = new List<Component>();
        private readonly List<GameObject> _cameraLifetimeRoots = new List<GameObject>();
        private readonly List<GameObject> _cameraLifetimeObservedRoots = new List<GameObject>();

        private object CameraLifetime(JObject command)
        {
            string op = (string)command["op"] ?? "status";
            if (!_silent || !Application.isBatchMode) throw new InvalidOperationException("Camera control requires isolated native process");
            if (op == "observe")
            {
                if (_cameraLifetimeHarmony == null)
                {
                    _cameraLifetimePath = Path.Combine(_directory, "camera-lifecycle.jsonl");
                    _cameraLifetimeHarmony = new Harmony("com.tcamp.runtimeprobe.camera-lifetime");
                    foreach (var method in new MethodBase[] {
                        AccessTools.Method(typeof(FalconMapCamera), "OnEnable"),
                        AccessTools.Method(typeof(FalconMapCamera), "OnDisable"),
                        AccessTools.Method(typeof(FalconMapCamera), "DestroyArrows"),
                        AccessTools.Method(typeof(Plugin).Assembly.GetType("TCAMultiplayer.GameplayBootstrap", true), "Dispose"),
                        AccessTools.Method(typeof(Plugin), "OnDestroy") })
                        _cameraLifetimeHarmony.Patch(method, prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(CameraLifetimePrefix)),
                            finalizer: new HarmonyMethod(typeof(RuntimeProbe), nameof(CameraLifetimeFinalizer)));
                    Application.quitting += CameraLifetimeQuitting;
                    CameraLifetimeLog("observer_enabled", null, null);
                }
            }
            else if (op == "enable")
            {
                var cameras = FlightGame.Instance?.Cameras ?? throw new InvalidOperationException("No flight cameras");
                cameras.SwitchToMapCamera(default(Rewired.InputActionEventData));
                var entries = Read(CameraLifetimeCurrent(), "TargetToMapCursor") as IDictionary;
                if (entries != null)
                    foreach (Component arrow in entries.Values)
                        if (arrow != null && !_cameraLifetimeObservedRoots.Any(r => ReferenceEquals(r, arrow.gameObject)))
                        {
                            if (_cameraLifetimeObservedRoots.Count >= 64) throw new InvalidOperationException("Camera root observation capacity");
                            _cameraLifetimeObservedRoots.Add(arrow.gameObject);
                        }
            }
            else if (op == "disable")
            {
                var cameras = FlightGame.Instance?.Cameras ?? throw new InvalidOperationException("No flight cameras");
                AccessTools.Method(typeof(FalconCameraController), "ShutdownAllCameras").Invoke(cameras, null);
            }
            else if (op == "retire_arrow")
            {
                var camera = CameraLifetimeCurrent() ?? throw new InvalidOperationException("No map camera");
                var entries = Read(camera, "TargetToMapCursor") as IDictionary ?? throw new InvalidOperationException("No arrow dictionary");
                var arrows = entries.Values.Cast<Component>().Where(x => x != null).ToArray();
                int index = (int?)command["index"] ?? 0;
                if (index < 0 || index >= arrows.Length) throw new ArgumentOutOfRangeException("index");
                var arrow = arrows[index]; var root = arrow.gameObject;
                _cameraLifetimeArrows.Add(arrow); _cameraLifetimeRoots.Add(root);
                string mode = (string)command["mode"] ?? "root";
                if (mode != "root" && mode != "component") throw new ArgumentException("Unknown retirement mode");
                CameraLifetimeLog("requested_retirement_" + mode, camera, null);
                Object.Destroy(mode == "root" ? (Object)root : arrow);
            }
            else if (op == "arm_early_dispose")
            {
                if (_cameraLifetimeHarmony == null) throw new InvalidOperationException("Enable lifecycle observation first");
                if (!_cameraLifetimeEarlyDisposeArmed)
                {
                    _cameraLifetimeEarlyDisposeArmed = true;
                    Application.quitting += CameraLifetimeDisposeEarly;
                }
            }
            else if (op != "status") throw new ArgumentException("Unknown camera_lifetime op");
            return new { camera = CameraLifetimeSnapshot(CameraLifetimeCurrent()),
                retained = _cameraLifetimeArrows.Select((a, i) => new {
                    arrow = CTrObject(a), root = CTrObject(_cameraLifetimeRoots[i]),
                    clrNull = ReferenceEquals(a, null), unityNull = a == null }).ToArray(),
                observedRoots = _cameraLifetimeObservedRoots.Select(CTrObject).ToArray(),
                earlyDisposeArmed = _cameraLifetimeEarlyDisposeArmed,
                observerEvents = _cameraLifetimeEvents, observerPath = _cameraLifetimePath };
        }

        private static FalconMapCamera CameraLifetimeCurrent()
            => FlightGame.Instance == null || FlightGame.Instance.Cameras == null ? null
                : Read(FlightGame.Instance.Cameras, "MapCam") as FalconMapCamera;

        private static JObject CameraLifetimeSnapshot(FalconMapCamera camera)
        {
            var method = AccessTools.Method(typeof(FalconMapCamera), "DestroyArrows");
            var patches = Harmony.GetPatchInfo(method);
            var result = new JObject { ["camera"] = CTrObject(camera),
                ["transpilers"] = new JArray(patches?.Transpilers.Select(p => new JObject {
                    ["owner"] = p.owner, ["method"] = p.PatchMethod.DeclaringType.FullName + "." + p.PatchMethod.Name }) ?? Enumerable.Empty<JObject>()) };
            if (camera == null) return result;
            var entries = Read(camera, "TargetToMapCursor") as IDictionary;
            result["cursor"] = CTrObject(Read(camera, "MapCursor") as Object);
            result["entryCount"] = entries?.Count;
            result["arrows"] = new JArray(entries?.Values.Cast<Object>().Select(CTrObject) ?? Enumerable.Empty<JObject>());
            var actions = Read(camera, "inputActionList");
            result["inputCollections"] = new JArray(actions == null ? Enumerable.Empty<JObject>() :
                actions.GetType().GetFields(Members).Where(f => typeof(ICollection).IsAssignableFrom(f.FieldType))
                .Select(f => new JObject { ["name"] = f.Name, ["count"] = (f.GetValue(actions) as ICollection)?.Count }));
            return result;
        }

        private static void CameraLifetimePrefix(object __instance, MethodBase __originalMethod)
            => CameraLifetimeLog("enter:" + __originalMethod.DeclaringType.FullName + "." + __originalMethod.Name,
                __instance as FalconMapCamera, null);

        private static Exception CameraLifetimeFinalizer(object __instance, MethodBase __originalMethod, Exception __exception)
        {
            CameraLifetimeLog("exit:" + __originalMethod.DeclaringType.FullName + "." + __originalMethod.Name,
                __instance as FalconMapCamera, __exception);
            return __exception;
        }

        private static void CameraLifetimeQuitting()
        { _cameraLifetimeQuitting = true; CameraLifetimeLog("Application.quitting", null, null); }

        private static void CameraLifetimeDisposeEarly()
        {
            // Explicit test control for the demonstrated reverse ordering. This
            // executes the real gameplay shutdown while the native map camera
            // is still active; Unity still owns its later OnDisable callback.
            CameraLifetimeLog("controlled_early_gameplay_dispose:enter", CameraLifetimeCurrent(), null);
            var plugin = Object.FindAnyObjectByType<Plugin>();
            var updater = Read(plugin, "_updates") as TCAMultiplayer.Updating.UpdateHost
                ?? throw new InvalidOperationException("Native quit control has no active update host");
            updater.Stop();
            CameraLifetimeLog("controlled_early_gameplay_dispose:exit", CameraLifetimeCurrent(), null);
        }

        private static void CameraLifetimeLog(string phase, FalconMapCamera camera, Exception exception)
        {
            if (_cameraLifetimePath == null || _cameraLifetimeEvents >= 256) return;
            try
            {
                var row = new JObject { ["sequence"] = ++_cameraLifetimeEvents, ["phase"] = phase,
                    ["utc"] = DateTime.UtcNow.ToString("o"), ["ticks"] = Stopwatch.GetTimestamp(),
                    ["frequency"] = Stopwatch.Frequency, ["frame"] = Time.frameCount,
                    ["quitting"] = _cameraLifetimeQuitting, ["snapshot"] = CameraLifetimeSnapshot(camera),
                    ["exception"] = exception?.ToString() };
                File.AppendAllText(_cameraLifetimePath, row.ToString(Formatting.None) + Environment.NewLine);
            }
            catch (Exception error)
            {
                // Recorder failure is evidence, never replacement of native result.
                File.AppendAllText(_cameraLifetimePath, JsonConvert.SerializeObject(new {
                    phase, observerError = error.ToString() }) + Environment.NewLine);
            }
        }
        // Hooks intentionally survive probe OnDestroy to observe later native
        // shutdown callbacks. They are process-local, test-copy-only and static;
        // restoration removes this entire test plugin after the process exits.
    }
}
