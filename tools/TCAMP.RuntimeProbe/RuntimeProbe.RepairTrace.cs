using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer;
using TCAMultiplayer.Core;
using UnityEngine;

namespace TCAMP.RuntimeProbe
{
    // Explicitly enabled test-copy observer. It never invokes an adapter or
    // changes canonical/native/application state. Capture is bounded and rare:
    // only calls marking an already-verified view produce detailed snapshots.
    public sealed partial class RuntimeProbe
    {
        private const string RepairTraceHarmonyId = "com.tcamp.runtimeprobe.repairtrace";
        private Harmony _repairTraceHarmony;
        private object _repairTraceWorld;
        private bool _repairTraceRunning;
        private int _repairTraceCapacity, _repairTraceOverflow, _repairTraceErrors;
        private long _repairTraceSelfTicks, _repairTraceMarkCalls, _repairTraceApplyCalls;
        private readonly List<JObject> _repairTraceEvents = new List<JObject>();
        private readonly Dictionary<object, JObject> _repairTracePending = new Dictionary<object, JObject>();
        private readonly Dictionary<string, int> _repairTraceSites = new Dictionary<string, int>();
        private JObject _repairTraceBefore, _repairTraceAfter;

        private object RepairTrace(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            if (op == "start")
            {
                if (_repairTraceRunning) throw new InvalidOperationException("Repair trace already running");
                if (!_silent || !Application.isBatchMode || session == null)
                    throw new InvalidOperationException("Repair trace requires isolated native session");
                int capacity = (int?)command["capacity"] ?? 512;
                if (capacity < 16 || capacity > 4096) throw new ArgumentOutOfRangeException("capacity");
                _repairTraceWorld = Read(_runner, "_world") ?? throw new InvalidOperationException("No native world");
                _repairTraceCapacity = capacity; _repairTraceEvents.Clear(); _repairTracePending.Clear();
                _repairTraceOverflow = _repairTraceErrors = 0;
                _repairTraceSelfTicks = _repairTraceMarkCalls = _repairTraceApplyCalls = 0;
                if (_repairTraceHarmony == null)
                {
                    _repairTraceSites.Clear();
                    _repairTraceHarmony = new Harmony(RepairTraceHarmonyId);
                    try
                    {
                        var type = _repairTraceWorld.GetType();
                        foreach (string name in new[] { "TryApply", "ApplyAircraft", "EnsureAircraftSystems", "ApplyStores",
                            "ApplyDamageState", "ApplyCountermeasure", "ApplyBullet", "ApplyMunition", "ApplyMapState", "ApplyScores" })
                            _repairTraceHarmony.Patch(AccessTools.Method(type, name) ?? throw new MissingMethodException(type.FullName, name),
                                transpiler: new HarmonyMethod(typeof(RuntimeProbe), nameof(RepairTraceTranspiler)));
                        _repairTraceHarmony.Patch(AccessTools.Method(type, "ApplyAndVerify"),
                            finalizer: new HarmonyMethod(typeof(RuntimeProbe), nameof(RepairTraceApplyFinalizer)));
                        _repairTraceHarmony.Patch(AccessTools.Method(type, "OnRemoved"),
                            finalizer: new HarmonyMethod(typeof(RuntimeProbe), nameof(RepairTraceRemovedFinalizer)));
                    }
                    catch { _repairTraceHarmony.UnpatchSelf(); _repairTraceHarmony = null; throw; }
                }
                _repairTraceBefore = RepairTraceBoundary(); _repairTraceAfter = null;
                _repairTraceRunning = true;
            }
            else if (op == "stop")
            {
                _repairTraceRunning = false; _repairTraceAfter = RepairTraceBoundary();
            }
            else if (op == "report")
            {
                if (_repairTraceRunning) throw new InvalidOperationException("Stop repair trace before serialization");
                return new { schemaVersion = 1, before = _repairTraceBefore, after = _repairTraceAfter,
                    events = _repairTraceEvents.ToArray(), pending = _repairTracePending.Count,
                    overflow = _repairTraceOverflow, observerErrors = _repairTraceErrors,
                    selfTicks = _repairTraceSelfTicks, stopwatchFrequency = Stopwatch.Frequency,
                    markCalls = _repairTraceMarkCalls, applyFinalizers = _repairTraceApplyCalls,
                    patchedSites = _repairTraceSites,
                    boundary = "Before existing MarkNativeMismatch call, only already-verified views. Exact caller and zero-based callsite ordinal. Subsequent adapter-return observation only; no validation/repair invocation. Stopwatch ticks are local process timestamps. Event snapshots and recorder time add diagnostic overhead." };
            }
            else if (op != "status") throw new ArgumentException("Unknown repair_trace op");
            return new { running = _repairTraceRunning, events = _repairTraceEvents.Count,
                pending = _repairTracePending.Count, overflow = _repairTraceOverflow, errors = _repairTraceErrors,
                patchedSites = _repairTraceSites, boundary = RepairTraceBoundary() };
        }

        private JObject RepairTraceBoundary() => new JObject {
            ["utc"] = DateTime.UtcNow.ToString("o"), ["ticks"] = Stopwatch.GetTimestamp(),
            ["frequency"] = Stopwatch.Frequency, ["frame"] = Time.frameCount,
            ["unscaledTime"] = Time.unscaledTime, ["simulationTime"] = Time.time,
            ["scope"] = CTrFields(CTrGet(_repairTraceWorld, "Scope"), "Session", "Match"),
            ["totals"] = CTrFields(_repairTraceWorld, "NativeChecks", "NativeMismatches", "NativeRepairs") };

        private static IEnumerable<CodeInstruction> RepairTraceTranspiler(IEnumerable<CodeInstruction> source, MethodBase __originalMethod)
        {
            var result = new List<CodeInstruction>(); int site = 0;
            var observer = AccessTools.Method(typeof(RuntimeProbe), nameof(RepairTraceMark));
            foreach (var instruction in source)
            {
                if (instruction.opcode == OpCodes.Call && instruction.operand is MethodInfo called
                    && called.Name == "MarkNativeMismatch" && called.DeclaringType == __originalMethod.DeclaringType)
                {
                    // Retain the original View on the stack for the unchanged call.
                    var copy = new CodeInstruction(OpCodes.Dup);
                    copy.labels.AddRange(instruction.labels); instruction.labels.Clear();
                    foreach (var block in instruction.blocks.Where(b => b.blockType != ExceptionBlockType.EndExceptionBlock).ToArray())
                    { copy.blocks.Add(block); instruction.blocks.Remove(block); }
                    result.Add(copy); result.Add(new CodeInstruction(OpCodes.Ldstr, __originalMethod.Name));
                    result.Add(new CodeInstruction(OpCodes.Ldc_I4, site++));
                    result.Add(new CodeInstruction(OpCodes.Call, observer));
                }
                result.Add(instruction);
            }
            if (site == 0) throw new InvalidOperationException("No mismatch sites in " + __originalMethod.Name);
            if (_active != null) _active._repairTraceSites[__originalMethod.Name] = site;
            return result;
        }

        private static void RepairTraceMark(object view, string caller, int site)
        {
            var probe = _active;
            if (probe == null || !probe._repairTraceRunning || view == null) return;
            long started = Stopwatch.GetTimestamp();
            try
            {
                probe._repairTraceMarkCalls++;
                var record = CTrGet(view, "Record"); var application = CTrGet(view, "Application");
                if (record == null || application == null || !Equals(CTrGet(application, "Pending"), false)
                    || !Equals(CTrGet(application, "Deferred"), false)
                    || !Equals(CTrGet(application, "VerifiedVersion"), CTrGet(record, "Version"))) return;
                if (!probe._repairTracePending.TryGetValue(view, out var entry))
                {
                    if (probe._repairTraceEvents.Count >= probe._repairTraceCapacity) { probe._repairTraceOverflow++; return; }
                    entry = new JObject { ["number"] = probe._repairTraceEvents.Count + 1,
                        ["began"] = probe.RepairTraceBoundary(), ["before"] = probe.RepairTraceSnapshot(view),
                        ["marks"] = new JArray(), ["attempts"] = new JArray() };
                    probe._repairTraceEvents.Add(entry); probe._repairTracePending.Add(view, entry);
                }
                var marks = (JArray)entry["marks"];
                if (marks.Count < 16) marks.Add(new JObject { ["caller"] = caller, ["site"] = site,
                    ["frame"] = Time.frameCount, ["ticks"] = Stopwatch.GetTimestamp(),
                    ["nativeAtSite"] = CTrNative(CTrGet(view, "Native") as Component) });
                else probe._repairTraceOverflow++;
            }
            catch (Exception ex) { probe.RepairTraceError(ex); }
            finally { probe._repairTraceSelfTicks += Stopwatch.GetTimestamp() - started; }
        }

        private static Exception RepairTraceApplyFinalizer(object __instance, object __0, bool __result, Exception __exception)
        {
            var probe = _active;
            if (probe == null || !probe._repairTraceRunning || !ReferenceEquals(__instance, probe._repairTraceWorld)) return __exception;
            probe._repairTraceApplyCalls++;
            if (!probe._repairTracePending.TryGetValue(__0, out var entry)) return __exception;
            long started = Stopwatch.GetTimestamp();
            try
            {
                var attempts = (JArray)entry["attempts"];
                if (attempts.Count < 32) attempts.Add(new JObject { ["at"] = probe.RepairTraceBoundary(),
                    ["returned"] = __result, ["escapedException"] = __exception?.GetType().FullName,
                    ["after"] = probe.RepairTraceSnapshot(__0) });
                else probe._repairTraceOverflow++;
                if (__result && __exception == null) probe._repairTracePending.Remove(__0);
            }
            catch (Exception ex) { probe.RepairTraceError(ex); }
            finally { probe._repairTraceSelfTicks += Stopwatch.GetTimestamp() - started; }
            return __exception;
        }

        private void RepairTraceError(Exception ex)
        {
            _repairTraceErrors++;
            if (_repairTraceErrors <= 8) _repairTraceEvents.Add(new JObject { ["observerError"] = ex.ToString() });
        }

        private static Exception RepairTraceRemovedFinalizer(object __instance, ulong __0, Exception __exception)
        {
            var probe = _active;
            if (probe == null || !probe._repairTraceRunning || !ReferenceEquals(__instance, probe._repairTraceWorld)
                || probe._repairTracePending.Count == 0) return __exception;
            long started = Stopwatch.GetTimestamp();
            try
            {
                foreach (var item in probe._repairTracePending.ToArray())
                {
                    if (!Equals(CTrGet(CTrGet(item.Key, "Record"), "Id"), __0)) continue;
                    item.Value["canonicalRemoval"] = new JObject { ["at"] = probe.RepairTraceBoundary(),
                        ["escapedException"] = __exception?.ToString(),
                        ["retainedNative"] = CTrObject(CTrGet(item.Key, "Native") as UnityEngine.Object) };
                    probe._repairTracePending.Remove(item.Key);
                }
            }
            catch (Exception ex) { probe.RepairTraceError(ex); }
            finally { probe._repairTraceSelfTicks += Stopwatch.GetTimestamp() - started; }
            return __exception;
        }

        private JObject RepairTraceSnapshot(object view)
        {
            var record = CTrGet(view, "Record"); ulong id = Convert.ToUInt64(CTrGet(record, "Id"));
            var records = CTrGet(CTrGet(_repairTraceWorld, "World"), "Objects") as IDictionary;
            var views = CTrGet(_repairTraceWorld, "_views") as IDictionary;
            var result = CTrSnapshot(_repairTraceWorld, records, views, id, false);
            var payload = CTrGet(record, "Payload") as byte[];
            result["payloadBase64"] = payload == null ? null : Convert.ToBase64String(payload);
            var native = CTrGet(view, "Native");
            var owners = CTrGet(_repairTraceWorld, "_bulletOwners") as IDictionary;
            var owner = owners != null && native != null && owners.Contains(native) ? owners[native] : null;
            result["bulletOwner"] = CTrFields(owner, "Id", "Life");
            result["nativeDataIdentity"] = CTrGet(native, "Data") == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(CTrGet(native, "Data"));
            string kind = CTrGet(record, "Kind")?.ToString();
            if (kind == "Bullet")
            {
                var expectedData = Falcon.GameDataBullets.GetByName((string)CTrGet(record, "Archetype"));
                result["expectedDataIdentity"] = expectedData == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(expectedData);
                result["dataReferenceMatches"] = ReferenceEquals(CTrGet(native, "Data"), expectedData);
            }
            if (kind == "Damage")
            {
                var damage = ConsistencyDecode("WorldDamageState", payload);
                ulong actor = Convert.ToUInt64(CTrGet(damage, "Actor"));
                var bodies = CTrGet(_repairTraceWorld, "_damageBodies") as IDictionary;
                var body = bodies != null && bodies.Contains(actor) ? bodies[actor] : null;
                result["damageActor"] = actor;
                result["damageExpectedParts"] = new JArray((CTrGet(damage, "Parts") as IEnumerable)?.Cast<object>()
                    .Select(p => CTrFields(p, "Key", "Hp", "Destroyed", "Detached")) ?? Enumerable.Empty<JObject>());
                result["damageNativeParts"] = new JArray((CTrGet(body, "Parts") as IEnumerable)?.Cast<object>()
                    .Select(p => new JObject { ["key"] = CTrField(p, "Key"), ["wasWing"] = CTrField(p, "WasWing"),
                        ["damage"] = CTrObject(CTrGet(p, "Damage") as UnityEngine.Object),
                        ["values"] = CTrFields(CTrGet(p, "Damage"), "HitPoints", "IsDestroyed"),
                        ["wing"] = CTrObject(CTrGet(p, "Wing") as UnityEngine.Object) }) ?? Enumerable.Empty<JObject>());
            }
            if (kind == "Aircraft")
            {
                result["actor"] = ConsistencyCanonicalActor(record);
                result["gun"] = CTrFields(CTrGet(CTrGet(native, "FireControl"), "Gun"), "Ammo", "IsFiring", "UseAmmo", "AmmoBeltIndex");
                result["belt"] = CTrFields(CTrGet(CTrGet(CTrGet(native, "FireControl"), "Gun"), "AmmoBelt"), "Index");
                result["radar"] = CTrFields(CTrGet(native, "Radar"), "IsOn", "OwnTarget", "Target", "enabled");
            }
            return result;
        }

        private void ShutdownRepairTrace()
        { _repairTraceRunning = false; _repairTraceHarmony?.UnpatchSelf(); _repairTraceHarmony = null; }
    }
}
