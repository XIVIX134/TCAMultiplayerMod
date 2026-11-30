using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.Weapons;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Core;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        // Diagnostic handles only: never consulted by replication, never recreate,
        // retire, acknowledge or schedule anything. Preserve evidence of an orphan
        // after production loses its handle, including on the rev10 baseline.
        private sealed class ConsistencyTransientWatch
        {
            internal int Number, Frame, RootId, NativeId, ControllerId;
            internal ulong Id;
            internal GameObject Root;
            internal Component Native, Controller;
            internal string Mutation;
        }
        private readonly List<ConsistencyTransientWatch> _consistencyTransientWatches = new List<ConsistencyTransientWatch>();
        private object _consistencyTransientSession;
        private ulong _consistencyTransientSessionId;
        private uint _consistencyTransientMatch;
        private int _consistencyTransientWatchNumber;
        private sealed class ConsistencyTransientEffectCall
        {
            internal RuntimeProbe Observer;
            internal int Frame, Prefab, Instance;
            internal float Time;
            internal string[] Paths, Callers;
            internal Vector3 Position;
            internal Object Native;
            internal bool Completed;
        }
        private static RuntimeProbe _consistencyTransientEffectObserver;
        private bool _consistencyTransientEffectPatched, _consistencyTransientEffectEnabled;
        private readonly Dictionary<int, string[]> _consistencyTransientEffectPrefabs = new Dictionary<int, string[]>();
        private readonly List<ConsistencyTransientEffectCall> _consistencyTransientEffectCalls = new List<ConsistencyTransientEffectCall>();
        private int _consistencyTransientEffectAttempts, _consistencyTransientEffectSuccesses, _consistencyTransientEffectErrors;
        private int _consistencyTransientEffectOverflow, _consistencyTransientEffectGeneration;

        private object ConsistencyTransient(GameSession session, JObject command)
        {
            if (session == null) throw new InvalidOperationException("Transient inspection requires a real session");
            string op = (string)command["op"] ?? "status";
            if (op != "status" && op != "corrupt" && op != "observe_effects")
                throw new ArgumentException("Transient op must be status, corrupt or observe_effects");
            if (!ReferenceEquals(session, _consistencyTransientSession) || session.SessionId != _consistencyTransientSessionId
                || session.MatchId != _consistencyTransientMatch)
            {
                _consistencyTransientWatches.Clear();
                _consistencyTransientEffectEnabled = false;
                if (ReferenceEquals(_consistencyTransientEffectObserver, this)) _consistencyTransientEffectObserver = null;
                _consistencyTransientEffectPrefabs.Clear();
                CTrResetEffects();
                _consistencyTransientSession = session;
                _consistencyTransientSessionId = session.SessionId;
                _consistencyTransientMatch = session.MatchId;
            }
            var replication = Read(_runner, "_world");
            if (replication == null) throw new InvalidOperationException("Native world adapter absent");
            var views = CTrGet(replication, "_views") as IDictionary;
            var records = CTrGet(CTrGet(replication, "World"), "Objects") as IDictionary;
            if (views == null || records == null) throw new NotSupportedException("World/view dictionaries unavailable");
            if (op == "observe_effects") return CTrConfigureEffects(session, command);
            bool effects = (bool?)command["effects"] ?? false;
            ulong[] ids;
            if (command["ids"] != null)
            {
                var array = command["ids"] as JArray ?? throw new ArgumentException("ids must be an array");
                ids = array.Values<ulong>().Distinct().ToArray();
                if (ids.Length == 0 || ids.Length > 64 || ids.Any(id => id == 0))
                    throw new ArgumentException("Request between one and 64 nonzero object ids");
            }
            else
            {
                if (op == "corrupt" || effects) throw new ArgumentException("corrupt and effects require explicit ids");
                ids = records.Keys.Cast<object>().Select(key => (ulong)key)
                    .Where(id => CTrTransient(CTrGet(records[id], "Kind")?.ToString()))
                    .Concat(_consistencyTransientWatches.Select(w => w.Id)).Distinct().OrderBy(id => id).ToArray();
            }
            if (effects && ids.Length > 8) throw new ArgumentException("Effect census is limited to eight explicit ids");
            JObject mutation = null;
            if (op == "corrupt")
            {
                if (session.IsHost || !_silent || !Application.isBatchMode
                    || !Environment.GetCommandLineArgs().Contains("--tcamp-probe-consistency-world"))
                    throw new InvalidOperationException("Mutation requires a silent batch-mode nonhost and startup --tcamp-probe-consistency-world");
                if (ids.Length != 1) throw new ArgumentException("Corrupt exactly one object per command");
                if ((ulong?)command["expectSession"] != session.SessionId || (uint?)command["expectMatch"] != session.MatchId)
                    throw new InvalidOperationException("Expected session/match missing or changed");
                ulong id = ids[0];
                var record = records.Contains(id) ? records[id] : null;
                var view = views.Contains(id) ? views[id] : null;
                if (record == null || view == null || !ReferenceEquals(record, CTrGet(view, "Record")))
                    throw new InvalidOperationException("Current canonical record/view absent or inconsistent");
                if (!CTrTransient(CTrGet(record, "Kind")?.ToString())) throw new ArgumentException("Not a transient object");
                if ((uint?)command["expectVersion"] != Convert.ToUInt32(CTrGet(record, "Version"), CultureInfo.InvariantCulture))
                    throw new InvalidOperationException("Expected canonical version missing or changed; suppress delivery and resample");
                var native = CTrGet(view, "Native") as Component;
                if (native == null || (int?)command["expectInstance"] != native.GetInstanceID())
                    throw new InvalidOperationException("Expected native instance missing, destroyed or changed");
                var motion = CTrMotion(replication, record, out string motionState);
                var inputs = CTrGet(replication, "_inputs");
                if (motionState != "value" || !Equals(CTrGet(inputs, "HasClock"), true))
                    throw new InvalidOperationException("Cannot establish live canonical lifetime without motion and host clock");
                double minRemaining = (double?)command["minRemaining"] ?? 5;
                if (double.IsNaN(minRemaining) || double.IsInfinity(minRemaining) || minRemaining < 3 || minRemaining > 120)
                    throw new ArgumentOutOfRangeException("minRemaining", "Use 3..120 seconds, default 5");
                double age = CTrNumber(motion, "Age") + Math.Max(0, ConsistencyHostTime(inputs) - CTrNumber(record, "CapturedAt"));
                if (CTrNumber(motion, "Terminal") != 0 || CTrNumber(motion, "Lifetime") - age < minRemaining)
                    throw new InvalidOperationException("Object is terminal or lacks the required remaining canonical lifetime");
                string kind = CTrGet(record, "Kind").ToString();
                // Bullet2Manager retains pooled components. Deleting one can poison
                // the pool itself, beyond the replica defect being tested.
                string change = (string)command["mutation"] ?? throw new ArgumentException("mutation is required");
                var before = CTrSnapshot(replication, records, views, id, effects);
                var controller = CTrController(native);
                var watch = new ConsistencyTransientWatch { Number = ++_consistencyTransientWatchNumber,
                    Id = id, Mutation = change, Frame = Time.frameCount, Root = native.gameObject,
                    RootId = native.gameObject.GetInstanceID(), Native = native, NativeId = native.GetInstanceID(),
                    Controller = controller, ControllerId = controller != null ? controller.GetInstanceID() : 0 };
                mutation = CTrCorrupt(native, controller, motion, kind, change, command);
                mutation["before"] = before;
                // Even an unsupported operation has a truthful before/after pair;
                // only performed mutations acquire persistent observation handles.
                if ((string)mutation["state"] == "applied" || (string)mutation["state"] == "destroy_requested")
                {
                    if (_consistencyTransientWatches.Count == 128) _consistencyTransientWatches.RemoveAt(0);
                    _consistencyTransientWatches.Add(watch);
                    mutation["watch"] = watch.Number;
                }
                mutation["after"] = CTrSnapshot(replication, records, views, id, effects);
            }
            int total = ids.Length;
            var selected = ids.Take(256).ToArray();
            return new JObject {
                ["domain"] = "transient", ["op"] = op, ["session"] = session.SessionId, ["match"] = session.MatchId,
                ["host"] = session.IsHost, ["local"] = session.LocalPeerId, ["frame"] = Time.frameCount,
                ["time"] = Time.unscaledTime, ["fixedTime"] = Time.fixedTime,
                ["hostTime"] = new JObject { ["state"] = "value", ["value"] = ConsistencyHostTime(CTrGet(replication, "_inputs")) },
                ["hasClock"] = CTrField(CTrGet(replication, "_inputs"), "HasClock"),
                ["total"] = total, ["truncated"] = total > selected.Length,
                ["mutation"] = mutation,
                ["objects"] = new JArray(selected.Select(id => CTrSnapshot(replication, records, views, id, effects))),
                ["watches"] = new JArray(_consistencyTransientWatches.Where(w => selected.Contains(w.Id)).Select(CTrWatch)),
                ["effectObservation"] = CTrObservedEffects(),
                ["boundary"] = "Native client defects and readback only; canonical state, accepted versions, scheduler and effect watermarks are never written. Destroy is deferred; poll watches after a later frame."
            };
        }

        private static JObject CTrCorrupt(Component native, Component controller, object motion, string kind, string change, JObject command)
        {
            switch (change)
            {
                case "delete_component":
                case "delete_root":
                    if (kind == "Bullet") return CTrResult("unsupported", "Bullet allocation belongs to a native pool; destructive deletion is excluded");
                    Object.Destroy(change == "delete_root" ? (Object)native.gameObject : native);
                    return CTrResult("destroy_requested", "Unity deferred destruction; immediate after snapshot is not cleanup proof");
                case "delete_controller":
                    if (!(native is Munition)) return CTrResult("unsupported", "Only native munitions use RemoteCampaignMissile");
                    if (controller == null) return CTrResult("absent", "RemoteCampaignMissile controller absent");
                    Object.Destroy(controller);
                    return CTrResult("destroy_requested", "Only presentation controller destroyed; native munition and motors retained");
                case "disable_controller":
                    if (!(native is Munition)) return CTrResult("unsupported", "Only native munitions use RemoteCampaignMissile");
                    if (!(controller is Behaviour control)) return CTrResult("absent", "Presentation behaviour absent");
                    if (!control.enabled) return CTrResult("already", "Controller is already disabled");
                    control.enabled = false;
                    return CTrResult("applied", "Presentation controller disabled");
                case "deactivate_root":
                    if (!native.gameObject.activeSelf) return CTrResult("already", "Root is already inactive");
                    native.gameObject.SetActive(false);
                    return CTrResult("applied", "Exact native allocation deactivated");
                case "disable_component":
                    if (!(native is Behaviour behaviour)) return CTrResult("unsupported", "Native component is not a Behaviour");
                    if (!behaviour.enabled) return CTrResult("already", "Component already disabled; client munitions are normally disabled");
                    behaviour.enabled = false;
                    return CTrResult("applied", "Native component disabled");
                case "lifetime":
                    string lifetimeField = kind == "Countermeasure" ? "TimeToLive" : kind == "Bullet" ? "Lifespan" : null;
                    if (lifetimeField == null) return CTrResult("unsupported", "Mutable native lifetime is supported only for CM and bullets");
                    float value = (float?)command["value"] ?? (float)(CTrNumber(motion, "Lifetime") + 30);
                    if (float.IsNaN(value) || float.IsInfinity(value) || value <= CTrNumber(motion, "Lifetime") || value > 7200)
                        throw new ArgumentOutOfRangeException("value", "Use a finite lifetime above canonical lifetime and at most 7200");
                    if (!CTrWritable(native, lifetimeField)) return CTrResult("unsupported", "Native lifetime field/setter unavailable");
                    if (Equals(CTrGet(native, lifetimeField), value)) return CTrResult("already", "Lifetime already equals requested corruption");
                    CTrSet(native, lifetimeField, value);
                    return CTrResult("applied", "Only native lifetime changed; canonical lifetime retained");
                case "clear_source":
                    if (CTrNumber(motion, "Source") == 0) return CTrResult("not_applicable", "Canonical source is already zero");
                    string sourceField = native is Munition ? "Ownship" : native is Bomblet ? "OwnShip" : native is Bullet2 ? "FiredFrom" : null;
                    if (sourceField == null || !CTrWritable(native, sourceField)) return CTrResult("unsupported", "Native source binding unavailable");
                    if (native is Munition && (controller == null || !CTrWritable(controller, "_ownerId")))
                        return CTrResult("unsupported", "Munition source corruption requires its controller owner field too");
                    if (native is Munition) CTrSet(controller, "_ownerId", 0UL);
                    CTrSet(native, sourceField, null);
                    return CTrResult("applied", "Native source cleared, including controller owner binding; canonical source unchanged");
                case "clear_target":
                    if (!(native is Munition munition)) return CTrResult("unsupported", "Target corruption requires a native munition");
                    if (CTrNumber(motion, "Target") == 0) return CTrResult("not_applicable", "Canonical target is already zero");
                    if (controller == null || !CTrWritable(controller, "_targetId"))
                        return CTrResult("unsupported", "Controller target field unavailable");
                    CTrSet(controller, "_targetId", 0UL);
                    munition.SetTarget(null);
                    return CTrResult("applied", "Native target and controller target binding cleared; canonical target unchanged");
                default: throw new ArgumentException("Unknown transient mutation: " + change);
            }
        }

        private static JObject CTrSnapshot(object replication, IDictionary records, IDictionary views, ulong id, bool effects)
        {
            var record = records.Contains(id) ? records[id] : null;
            var view = views.Contains(id) ? views[id] : null;
            string kind = CTrGet(record, "Kind")?.ToString() ?? CTrGet(CTrGet(view, "Record"), "Kind")?.ToString();
            var native = CTrGet(view, "Native") as Component;
            string table = kind == "Munition" || kind == "Bomblet" ? "_munitions" : kind == "Countermeasure" ? "_countermeasures" : kind == "Bullet" ? "_bullets" : null;
            var bodies = table == null ? null : CTrGet(replication, table) as IDictionary;
            var body = bodies != null && bodies.Contains(id) ? bodies[id] : null;
            // Host has no replica view; expose its actual tracked body for comparison.
            var bodyNative = CTrGet(body, "Native") as Component;
            var actual = native != null ? native : bodyNative;
            var retainedRoot = CTrGet(body, "Root") as GameObject;
            var root = retainedRoot != null ? retainedRoot : actual != null ? actual.gameObject : null;
            var controller = CTrController(actual);
            var motion = CTrMotion(replication, record, out string motionState);
            var inputs = CTrGet(replication, "_inputs");
            JToken estimatedAge = JValue.CreateNull(), remaining = JValue.CreateNull();
            if (motionState == "value" && Equals(CTrGet(inputs, "HasClock"), true))
            {
                double age = CTrNumber(motion, "Age") + Math.Max(0, ConsistencyHostTime(inputs) - CTrNumber(record, "CapturedAt"));
                estimatedAge = age; remaining = CTrNumber(motion, "Lifetime") - age;
            }
            var app = CTrGet(view, "Application");
            return new JObject {
                ["id"] = id, ["kind"] = kind, ["recordPresent"] = record != null, ["viewPresent"] = view != null,
                ["sameRecordReference"] = record != null && ReferenceEquals(record, CTrGet(view, "Record")),
                ["canonical"] = CTrRecord(record), ["viewRecord"] = CTrRecord(CTrGet(view, "Record")),
                ["motionState"] = motionState, ["motion"] = CTrFields(motion, "Age", "Lifetime", "Terminal", "Source", "Target", "Tracking",
                    "Event", "Effect", "Request", "Epoch", "X", "Y", "Z", "Vx", "Vy", "Vz", "Qx", "Qy", "Qz", "Qw", "Gravity"),
                ["estimatedAge"] = estimatedAge, ["remaining"] = remaining,
                ["appliedVersion"] = CTrField(view, "AppliedVersion"), ["application"] = CTrField(view, "Application"),
                ["verification"] = CTrFields(app, "VerifiedVersion", "LastAttemptVersion", "Pending", "Deferred", "Checks", "Mismatches", "Repairs", "VerifiedAt", "NextAttemptAt"),
                ["effects"] = CTrFields(view, "LastEffect", "PendingEffect", "EffectRetryUntil"),
                ["native"] = CTrNative(actual), ["viewNative"] = CTrObject(native), ["root"] = CTrObject(root),
                ["tracked"] = body != null, ["trackedNative"] = CTrObject(bodyNative), ["retainedRoot"] = CTrField(body, "Root"),
                ["controller"] = CTrNative(controller),
                ["controllerFields"] = CTrFields(controller, "_munition", "_ownerId", "_targetId", "_tracking", "_latestAge", "_motorAge", "_hasAppliedFlight", "_acceptedFlight"),
                ["controllerFlight"] = CTrFields(CTrGet(controller, "_acceptedFlight"), "SecondsSinceLaunch", "HasFlightState"),
                ["bufferCount"] = CTrField(CTrGet(controller, "_buffer"), "Count"),
                ["sourceExpected"] = CTrTarget(replication, motion, "Source"), ["targetExpected"] = CTrTarget(replication, motion, "Target"),
                ["motors"] = CTrMotors(actual),
                ["effectCensus"] = effects ? CTrEffects(motion) : CTrResult("not_requested", "Set effects=true with explicit ids for a native effect census")
            };
        }

        private static JObject CTrRecord(object record)
        {
            if (record == null) return CTrResult("absent", "Canonical record absent");
            var result = CTrFields(record, "Id", "Version", "Kind", "Owner", "Life", "Archetype", "CapturedAt");
            result["scope"] = CTrFields(CTrGet(record, "Scope"), "Session", "Match");
            var payload = CTrGet(record, "Payload") as byte[];
            result["payloadBytes"] = payload == null ? (JToken)JValue.CreateNull() : payload.Length;
            if (payload != null)
                using (var sha = SHA256.Create()) result["payloadSha256"] = BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", "");
            return result;
        }

        private static JObject CTrNative(Component component)
        {
            var result = CTrObject(component);
            if (component == null) return result;
            result["fields"] = CTrFields(component, "enabled", "IsActive", "IsLaunched", "HasExploded", "isFired", "TimeToLive", "Lifespan",
                "timeSinceLaunch", "SecondsSinceLaunch", "FlightTime", "Ownship", "OwnShip", "FiredFrom", "Target", "Gravity", "velocity", "position", "rotation", "Velocity", "Position");
            result["dataName"] = CTrField(CTrGet(component, "Data") ?? CTrGet(component, "storeData"), "Name");
            result["effectPaths"] = CTrFields(CTrGet(CTrGet(component, "Data") ?? CTrGet(component, "storeData"), "Effects"), "Air", "Ground", "Water");
            result["colliders"] = new JArray(component.GetComponentsInChildren<Collider>(true).Select(c => CTrObject(c)));
            if (component is Munition munition)
                result["selfDestructRemaining"] = munition.GetTimeBeforeSelfDestruct();
            return result;
        }

        private static JObject CTrMotors(Component native)
        {
            var motors = CTrRead(native, "Motors", out string state);
            var result = new JObject { ["state"] = state };
            if (state == "value" && motors is IEnumerable sequence)
                result["items"] = new JArray(sequence.Cast<object>().Select((m, i) => new JObject {
                    ["index"] = i, ["type"] = m?.GetType().FullName,
                    ["identity"] = m == null ? 0 : RuntimeHelpers.GetHashCode(m),
                    ["fields"] = CTrFields(m, "IsPrimed", "IsFired", "IsFiring", "IsBurnedOut", "TimeSincePrimed", "TimeSinceFired", "TimeUntilFire", "TimeUntilBurnout", "Thrust", "MotorFX", "Discard") }));
            return result;
        }

        private static JObject CTrTarget(object replication, object motion, string field)
        {
            var value = CTrRead(motion, field, out string state);
            if (state != "value") return CTrResult(state, "Canonical target id unavailable");
            ulong id = Convert.ToUInt64(value, CultureInfo.InvariantCulture);
            var targets = CTrGet(replication, "_targets") as IDictionary;
            return new JObject { ["id"] = id, ["state"] = targets == null ? "unsupported" : id == 0 ? "none" : targets.Contains(id) ? "registered" : "absent",
                ["native"] = CTrObject(targets != null && targets.Contains(id) ? targets[id] as Object : null) };
        }

        private static JObject CTrWatch(ConsistencyTransientWatch watch) => new JObject {
            ["watch"] = watch.Number, ["id"] = watch.Id, ["mutation"] = watch.Mutation, ["requestedFrame"] = watch.Frame,
            ["originalRootId"] = watch.RootId, ["originalNativeId"] = watch.NativeId, ["originalControllerId"] = watch.ControllerId,
            ["root"] = CTrObject(watch.Root), ["native"] = CTrObject(watch.Native), ["controller"] = CTrObject(watch.Controller)
        };

        private object CTrConfigureEffects(GameSession session, JObject command)
        {
            if (session.IsHost || !_silent || !Application.isBatchMode
                || !Environment.GetCommandLineArgs().Contains("--tcamp-probe-consistency-world"))
                throw new InvalidOperationException("Effect observer requires a silent batch-mode nonhost with explicit consistency startup flag");
            bool enabled = (bool?)command["enabled"] ?? true;
            if (!enabled)
            {
                _consistencyTransientEffectEnabled = false;
                if (ReferenceEquals(_consistencyTransientEffectObserver, this)) _consistencyTransientEffectObserver = null;
                return CTrObservedEffects();
            }
            var paths = (command["paths"] as JArray)?.Values<string>().Distinct().ToArray();
            if (paths == null || paths.Length == 0 || paths.Length > 16 || paths.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 128))
                throw new ArgumentException("paths must contain 1..16 native effect resource paths from native.effectPaths or motion.Effect");
            var prefabs = new Dictionary<int, List<string>>();
            foreach (string path in paths)
            {
                var prefab = Falcon.GameData.GetResource(path);
                if (prefab == null) throw new InvalidOperationException("Effect prefab unavailable: " + path);
                int key = prefab.GetInstanceID();
                if (!prefabs.TryGetValue(key, out var names)) prefabs[key] = names = new List<string>();
                names.Add(path);
            }
            if (!_consistencyTransientEffectPatched)
            {
                // Live Unity IL: Instantiate<T>(T, Vector3, Quaternion) forwards
                // to this managed overload, which calls Internal_InstantiateSingle.
                // Intercept the wrapper, never detour the extern/native function.
                var method = typeof(Object).GetMethods(BindingFlags.Public | BindingFlags.Static).SingleOrDefault(m =>
                    m.Name == "Instantiate" && !m.IsGenericMethod && m.GetParameters().Select(p => p.ParameterType)
                        .SequenceEqual(new[] { typeof(Object), typeof(Vector3), typeof(Quaternion) }));
                if (method == null || method.GetMethodBody() == null) throw new NotSupportedException("Managed native instantiation wrapper unavailable");
                if (_harmony == null) throw new InvalidOperationException("Probe Harmony instance absent");
                _harmony.Patch(method, prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(CTrEffectStarting)),
                    postfix: new HarmonyMethod(typeof(RuntimeProbe), nameof(CTrEffectCompleted)));
                _consistencyTransientEffectPatched = true;
            }
            _consistencyTransientEffectPrefabs.Clear();
            foreach (var pair in prefabs) _consistencyTransientEffectPrefabs.Add(pair.Key, pair.Value.ToArray());
            // Every re-arm is an explicit new observation interval. Archive its
            // previous receipt before re-arming, and do a real positive control.
            CTrResetEffects();
            _consistencyTransientEffectEnabled = true;
            _consistencyTransientEffectObserver = this;
            return CTrObservedEffects();
        }

        private void CTrResetEffects()
        {
            _consistencyTransientEffectCalls.Clear();
            _consistencyTransientEffectAttempts = _consistencyTransientEffectSuccesses = _consistencyTransientEffectErrors = _consistencyTransientEffectOverflow = 0;
            _consistencyTransientEffectGeneration++;
        }

        private static void CTrEffectStarting(Object __0, Vector3 __1, out ConsistencyTransientEffectCall __state)
        {
            __state = null;
            var observer = _consistencyTransientEffectObserver;
            if (observer == null || !observer._consistencyTransientEffectEnabled || __0 == null) return;
            try
            {
                // A later scene/session cannot inherit an armed observation.
                var session = Read(observer._runner, "_activeSession") as GameSession;
                if (!ReferenceEquals(session, observer._consistencyTransientSession) || session == null
                    || session.SessionId != observer._consistencyTransientSessionId || session.MatchId != observer._consistencyTransientMatch) return;
                int prefab = __0.GetInstanceID();
                if (!observer._consistencyTransientEffectPrefabs.TryGetValue(prefab, out var paths)) return;
                var call = new ConsistencyTransientEffectCall { Observer = observer, Frame = Time.frameCount, Time = Time.unscaledTime,
                    Prefab = prefab, Paths = paths, Position = __1,
                    Callers = (new System.Diagnostics.StackTrace(false).GetFrames() ?? Array.Empty<System.Diagnostics.StackFrame>())
                        .Select(f => f.GetMethod()).Where(m => m?.DeclaringType?.FullName == "TCAMultiplayer.Sync.NativeWorldReplication")
                        .Select(m => m.Name).ToArray() };
                observer._consistencyTransientEffectAttempts++;
                if (observer._consistencyTransientEffectCalls.Count < 512) observer._consistencyTransientEffectCalls.Add(call);
                else observer._consistencyTransientEffectOverflow++;
                __state = call;
            }
            catch (Exception) { observer._consistencyTransientEffectErrors++; } // Observation must not affect the native call.
        }

        private static void CTrEffectCompleted(Object __result, ConsistencyTransientEffectCall __state)
        {
            if (__state == null) return;
            try
            {
                __state.Completed = true; __state.Native = __result;
                __state.Instance = __result != null ? __result.GetInstanceID() : 0;
                if (__result != null) __state.Observer._consistencyTransientEffectSuccesses++;
            }
            catch (Exception) { __state.Observer._consistencyTransientEffectErrors++; }
        }

        private JObject CTrObservedEffects() => new JObject {
            ["enabled"] = _consistencyTransientEffectEnabled, ["patched"] = _consistencyTransientEffectPatched,
            ["generation"] = _consistencyTransientEffectGeneration, ["session"] = _consistencyTransientSessionId, ["match"] = _consistencyTransientMatch,
            ["frame"] = Time.frameCount, ["time"] = Time.unscaledTime,
            ["attempts"] = _consistencyTransientEffectAttempts, ["successes"] = _consistencyTransientEffectSuccesses,
            ["callbackErrors"] = _consistencyTransientEffectErrors, ["overflow"] = _consistencyTransientEffectOverflow,
            ["filters"] = new JArray(_consistencyTransientEffectPrefabs.Select(p => new JObject { ["prefabInstance"] = p.Key, ["paths"] = new JArray(p.Value) })),
            ["events"] = new JArray(_consistencyTransientEffectCalls.Select(c => new JObject {
                ["frame"] = c.Frame, ["time"] = c.Time, ["paths"] = new JArray(c.Paths), ["prefabInstance"] = c.Prefab,
                ["position"] = CTrJson(c.Position), ["callers"] = new JArray(c.Callers), ["completed"] = c.Completed,
                ["createdInstance"] = c.Instance, ["nativeNow"] = CTrObject(c.Native) })),
            ["coverage"] = "Passive Object.Instantiate(Object,Vector3,Quaternion) prefix/postfix for exact prefab instances; covers the production munition effect call. No pooled bullet effects or other Instantiate overloads. A native positive control on this peer/build is required before zero counts prove no replay."
        };

        // A census is evidence at this instant, not a counter of spawns between
        // polls. Native lifetime components are observed, never stripped/disabled.
        private static JObject CTrEffects(object motion)
        {
            string effect = CTrGet(motion, "Effect") as string;
            if (string.IsNullOrEmpty(effect)) return CTrResult("absent", "Canonical effect path empty or motion absent");
            try
            {
                var prefab = Falcon.GameData.GetResource(effect);
                if (prefab == null) return CTrResult("absent", "Canonical native effect prefab unavailable: " + effect);
                string clone = prefab.name + "(Clone)";
                var instances = Resources.FindObjectsOfTypeAll<GameObject>().Where(g => g != null && g.scene.IsValid()
                    && (g.name == clone || g.name == prefab.name)).ToArray();
                return new JObject { ["state"] = "value", ["path"] = effect, ["prefabName"] = prefab.name, ["count"] = instances.Length,
                    ["truncated"] = instances.Length > 64, ["instances"] = new JArray(instances.Take(64).Select(g => new JObject {
                        ["root"] = CTrObject(g),
                        ["components"] = new JArray(g.GetComponents<Component>().Where(c => c != null).Select(c => new JObject {
                            ["native"] = CTrObject(c), ["lifetime"] = CTrFields(c, "Lifetime", "LifeTime", "TimeToLive", "lifetime", "timeToLive") })),
                        ["particles"] = new JArray(g.GetComponentsInChildren<ParticleSystem>(true).Select(p => new JObject {
                            ["native"] = CTrObject(p), ["time"] = p.time, ["playing"] = p.isPlaying, ["count"] = p.particleCount })) })) };
            }
            catch (Exception ex) { return CTrResult("error", ex.GetType().Name + ": " + ex.Message); }
        }

        private static object CTrMotion(object replication, object record, out string state)
        {
            if (record == null) { state = "absent"; return null; }
            try
            {
                var type = replication.GetType().Assembly.GetType("TCAMultiplayer.Protocol.WorldMotionState");
                var method = type?.GetMethod("Deserialize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null, new[] { typeof(byte[]) }, null);
                if (method == null) { state = "unsupported"; return null; }
                var payload = CTrGet(record, "Payload") as byte[];
                if (payload == null) { state = "absent"; return null; }
                var motion = method.Invoke(null, new object[] { payload });
                state = motion == null ? "invalid" : "value";
                return motion;
            }
            catch (Exception ex) { state = "error:" + ex.GetType().Name; return null; }
        }

        private static Component CTrController(Component native) => native == null ? null
            : native.GetComponents<Component>().FirstOrDefault(c => c != null && c.GetType().FullName == "TCAMultiplayer.Sync.RemoteCampaignMissile");
        private static bool CTrTransient(string kind) => kind == "Munition" || kind == "Bomblet" || kind == "Countermeasure" || kind == "Bullet";
        private static JObject CTrResult(string state, string detail) => new JObject { ["state"] = state, ["detail"] = detail };
        private static double CTrNumber(object owner, string member)
        {
            var value = CTrRead(owner, member, out string state);
            if (state != "value") throw new InvalidOperationException("Required numeric member unavailable: " + member + " (" + state + ")");
            double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (double.IsNaN(number) || double.IsInfinity(number)) throw new InvalidOperationException("Nonfinite numeric member: " + member);
            return number;
        }
        private static double ConsistencyHostTime(object inputs)
        {
            if (inputs == null) return 0;
            var now = CTrGet(inputs, "_now") as Func<double>;
            var session = CTrGet(inputs, "_session") as GameSession;
            if (now == null || session == null) throw new InvalidOperationException("Passive native clock fields unavailable");
            if (session.IsHost) return now();
            if (!(bool)(CTrGet(inputs, "_clockKnown") ?? false)) return 0;
            // Same observation as HostTime without mutating its monotonic latch.
            return Math.Max(CTrNumber(inputs, "_lastEstimate"), now() + CTrNumber(inputs, "_offset"));
        }
        private static JObject CTrFields(object owner, params string[] names)
        {
            var result = new JObject();
            foreach (string name in names) result[name] = CTrField(owner, name);
            return result;
        }
        private static JObject CTrField(object owner, string name)
        {
            var value = CTrRead(owner, name, out string state);
            return new JObject { ["state"] = state, ["value"] = CTrJson(value) };
        }
        private static object CTrGet(object owner, string name) => CTrRead(owner, name, out _);
        private static object CTrRead(object owner, string name, out string state)
        {
            if (ReferenceEquals(owner, null)) { state = "owner_absent"; return null; }
            if (owner is Object unity && unity == null) { state = "owner_destroyed"; return null; }
            var member = CTrMember(owner.GetType(), name);
            if (member == null) { state = "unsupported"; return null; }
            try
            {
                object value = member is FieldInfo field ? field.GetValue(owner) : ((PropertyInfo)member).GetValue(owner, null);
                state = ReferenceEquals(value, null) ? "null" : value is Object obj && obj == null ? "destroyed" : "value";
                return value;
            }
            catch (Exception ex) { state = "error:" + ex.GetType().Name; return null; }
        }
        private static MemberInfo CTrMember(Type type, string name)
        {
            for (; type != null; type = type.BaseType)
            {
                var field = type.GetField(name, Members | BindingFlags.DeclaredOnly);
                if (field != null) return field;
                var property = type.GetProperty(name, Members | BindingFlags.DeclaredOnly);
                if (property != null && property.GetIndexParameters().Length == 0) return property;
            }
            return null;
        }
        private static bool CTrWritable(object owner, string name)
        {
            var member = owner == null ? null : CTrMember(owner.GetType(), name);
            return member is FieldInfo field ? !field.IsInitOnly : member is PropertyInfo property && property.GetSetMethod(true) != null;
        }
        private static void CTrSet(object owner, string name, object value)
        {
            var member = CTrMember(owner.GetType(), name);
            if (member is FieldInfo field) field.SetValue(owner, value);
            else if (member is PropertyInfo property) property.SetValue(owner, value, null);
            else throw new MissingMemberException(owner.GetType().FullName, name);
        }
        private static JToken CTrJson(object value)
        {
            if (ReferenceEquals(value, null)) return JValue.CreateNull();
            if (value is Object native) return CTrObject(native);
            if (value is Vector3 vector) return new JArray(vector.x, vector.y, vector.z);
            if (value is Quaternion rotation) return new JArray(rotation.x, rotation.y, rotation.z, rotation.w);
            if (value is Enum) return value.ToString();
            if (value is string || value is bool || value.GetType().IsPrimitive || value is decimal) return JToken.FromObject(value);
            return new JObject { ["type"] = value.GetType().FullName }; // Never serialize a Unity graph/delegate.
        }
        private static JObject CTrObject(Object value)
        {
            if (ReferenceEquals(value, null)) return new JObject { ["state"] = "absent", ["instance"] = 0 };
            var result = new JObject { ["state"] = value == null ? "destroyed" : "alive", ["type"] = value.GetType().FullName };
            try { result["instance"] = value.GetInstanceID(); }
            catch (Exception) { result["instance"] = JValue.CreateNull(); }
            if (value == null) return result;
            result["name"] = value.name;
            var go = value as GameObject ?? (value as Component)?.gameObject;
            if (go != null)
            {
                result["rootInstance"] = go.GetInstanceID(); result["activeSelf"] = go.activeSelf;
                result["activeInHierarchy"] = go.activeInHierarchy;
                result["position"] = CTrJson(go.transform.position);
            }
            if (value is Behaviour behaviour) result["enabled"] = behaviour.enabled;
            if (value is Collider collider) result["enabled"] = collider.enabled;
            return result;
        }
    }
}
