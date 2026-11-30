using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Threading;
using Falcon.UniversalAircraft;
using Falcon.Weapons;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer;
using TCAMultiplayer.Core;
using TCAMultiplayer.Transport;
using UnityEngine;

namespace TCAMP.RuntimeProbe
{
    // Test-only, opt-in observer. No adapter, readiness, repair, or simulation calls.
    public sealed partial class RuntimeProbe
    {
        private const string PerformanceHash = "85EECBD0AC7186B93A0FA5ED2851202B2E29F6751F6B330C862E4DB957D73573";
        private const string PerformanceHarmonyId = "com.tcamp.runtimeprobe.performance.r1";
        private static readonly string[] PerformanceMethods = { "Update", "ApplyAndVerify", "NativeMatches", "TryApply", "UpdateNativeViews" };
        private static volatile PerformanceWindow _performanceActive;
        private PerformanceWindow _performanceWindow;
        private Harmony _performanceHarmony;
        private string _performanceMode = "off", _performanceHash, _performanceExpectedHash = PerformanceHash;
        private bool _performanceMethodsEnabled, _performanceUdpEnabled, _performanceCountsEnabled;
        private readonly bool[] _performanceMethodAvailable = new bool[PerformanceMethods.Length];
        private FieldInfo _performanceRunnerWorld, _performanceStates, _performanceStateWorld, _performanceObjects;
        private FieldInfo _performanceTargets, _performanceChecks, _performanceMismatches, _performanceRepairs;
        private FieldInfo _performanceReceiveState, _performanceQueue, _performanceSocket;
        private FieldInfo _performanceViews, _performanceViewApplication, _performanceViewRecord, _performanceRecordVersion;
        private FieldInfo _performancePending, _performanceDeferred, _performanceVerified, _performanceSendPending;
        private FieldInfo _performancePendingOrder, _performancePendingStates, _performanceAdaptiveRate;
        private long _performanceGeneration;
        [ThreadStatic] private static int _performanceDepth;

        private void InitializePerformance()
        {
            // Deliberately no reflection scans, hashing, patches or timers at startup.
            _performanceMode = "off";
        }

        private object Performance(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            switch (op)
            {
                case "configure":
                    PerformanceRequireIdle();
                    ConfigurePerformance((string)command["mode"] ?? "off",
                        (bool?)command["methodTimings"] ?? true, (bool?)command["udp"] ?? true,
                        (bool?)command["nativeCounts"] ?? true, (string)command["expectedSha256"] ?? PerformanceHash);
                    return PerformanceStatus();
                case "start":
                    PerformanceRequireIdle();
                    if (_performanceHash != _performanceExpectedHash) throw new InvalidOperationException("Configure performance before starting a window");
                    double seconds = PerformanceNumber(command, "seconds", 120, 1, 3600);
                    double delay = PerformanceNumber(command, "startDelaySeconds", 0, 0, 10);
                    double every = PerformanceNumber(command, "countEverySeconds", 1, .25, 60);
                    int capacity = (int)PerformanceNumber(command, "capacity", 32768, 8192, 262144);
                    string label = (string)command["label"] ?? "window";
                    if (label.Length > 128) throw new ArgumentException("Performance label exceeds 128 characters");
                    _performanceWindow = new PerformanceWindow(++_performanceGeneration, label, _performanceMode,
                        seconds, every, capacity, _performanceMethodsEnabled, _performanceUdpEnabled,
                        _performanceCountsEnabled, _performanceMethodAvailable);
                    _performanceWindow.ArmedAt = Stopwatch.GetTimestamp();
                    _performanceWindow.ArmDeadline = _performanceWindow.ArmedAt + PerformanceTicks(delay);
                    _performanceWindow.Armed = true;
                    return PerformanceStatus();
                case "stop":
                    if (_performanceWindow == null) throw new InvalidOperationException("No performance window");
                    FreezePerformance(Stopwatch.GetTimestamp(), "command");
                    return PerformanceStatus();
                case "report":
                    if (_performanceWindow == null || !_performanceWindow.Frozen)
                        throw new InvalidOperationException("Performance report requires a frozen window");
                    return PerformanceReport(_performanceWindow);
                case "status": return PerformanceStatus();
                default: throw new ArgumentException("Unknown performance op: " + op);
            }
        }

        private static double PerformanceNumber(JObject command, string key, double fallback, double min, double max)
        {
            double value = (double?)command[key] ?? fallback;
            if (double.IsNaN(value) || double.IsInfinity(value) || value < min || value > max)
                throw new ArgumentException(key + " must be in [" + min + "," + max + "]");
            return value;
        }

        private void PerformanceRequireIdle()
        {
            if (_performanceWindow != null && (_performanceWindow.Armed || _performanceWindow.Running))
                throw new InvalidOperationException("Stop the current performance window first");
        }

        private object PerformanceStatus() => new {
            schemaVersion = 1, mode = _performanceMode,
            clockTicks = Stopwatch.GetTimestamp(), clockFrequency = Stopwatch.Frequency,
            armed = _performanceWindow?.Armed ?? false, running = _performanceWindow?.Running ?? false,
            frozen = _performanceWindow?.Frozen ?? false, label = _performanceWindow?.Label,
            generation = _performanceWindow?.Generation ?? 0, methodTimings = _performanceMethodsEnabled,
            udp = _performanceUdpEnabled, nativeCounts = _performanceCountsEnabled,
            expectedProductionSha256 = _performanceExpectedHash, productionSha256 = _performanceHash,
            hooksInstalled = _performanceHarmony != null
        };

        private void ShutdownPerformance()
        {
            var window = _performanceWindow;
            if (window != null)
                lock (window.Gate) { window.Accepting = false; window.Running = false; window.Armed = false; }
            _performanceActive = null;
            _performanceHarmony?.UnpatchSelf();
            _performanceHarmony = null;
        }

        private void ConfigurePerformance(string mode, bool methods, bool udp, bool counts, string expectedHash)
        {
            if (mode != "off" && mode != "interval" && mode != "full")
                throw new ArgumentException("mode must be off, interval, or full");
            if (expectedHash == null || expectedHash.Length != 64 || expectedHash.Any(c => !Uri.IsHexDigit(c)))
                throw new ArgumentException("expectedSha256 must be an explicit SHA256 digest");
            _performanceExpectedHash = expectedHash.ToUpperInvariant();
            _performanceActive = null;
            _performanceHarmony?.UnpatchSelf();
            _performanceHarmony = null;
            _performanceMode = "off";
            _performanceMethodsEnabled = _performanceUdpEnabled = _performanceCountsEnabled = false;
            Array.Clear(_performanceMethodAvailable, 0, _performanceMethodAvailable.Length);
            using (var stream = File.OpenRead(typeof(Plugin).Assembly.Location))
            using (var hash = SHA256.Create())
                _performanceHash = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
            if (_performanceHash != _performanceExpectedHash)
                throw new InvalidOperationException("Performance observer requires exact production SHA256 " + _performanceExpectedHash);
            var native = typeof(Plugin).Assembly.GetType("TCAMultiplayer.Sync.NativeWorldReplication", true);
            _performanceRunnerWorld = AccessTools.Field(typeof(PluginRunner), "_world");
            _performanceStates = AccessTools.Field(native, "_states");
            _performanceStateWorld = AccessTools.Field(_performanceStates.FieldType, "<World>k__BackingField");
            _performanceObjects = AccessTools.Field(_performanceStateWorld.FieldType, "_objects");
            _performanceTargets = AccessTools.Field(native, "_targets");
            _performanceChecks = AccessTools.Field(native, "<NativeChecks>k__BackingField");
            _performanceMismatches = AccessTools.Field(native, "<NativeMismatches>k__BackingField");
            _performanceRepairs = AccessTools.Field(native, "<NativeRepairs>k__BackingField");
            _performanceReceiveState = AccessTools.Field(typeof(DirectUdpTransport), "_receiveState");
            _performanceSocket = AccessTools.Field(typeof(DirectUdpTransport), "_udpClient");
            _performanceQueue = AccessTools.Field(_performanceReceiveState.FieldType, "Queue");
            _performanceViews = AccessTools.Field(native, "_views");
            var viewType = native.GetNestedType("View", BindingFlags.NonPublic);
            _performanceViewApplication = AccessTools.Field(viewType, "Application");
            _performanceViewRecord = AccessTools.Field(viewType, "Record");
            _performanceRecordVersion = AccessTools.Field(_performanceViewRecord.FieldType, "<Version>k__BackingField");
            var applicationType = _performanceViewApplication.FieldType;
            _performancePending = AccessTools.Field(applicationType, "<Pending>k__BackingField");
            _performanceDeferred = AccessTools.Field(applicationType, "<Deferred>k__BackingField");
            _performanceVerified = AccessTools.Field(applicationType, "<VerifiedVersion>k__BackingField");
            _performanceSendPending = AccessTools.Field(_performanceStates.FieldType, "_pending");
            var pendingType = _performanceStates.FieldType.GetNestedType("PendingPeer", BindingFlags.NonPublic);
            _performancePendingOrder = AccessTools.Field(pendingType, "Order");
            _performancePendingStates = AccessTools.Field(pendingType, "States");
            _performanceAdaptiveRate = AccessTools.Field(typeof(PluginRunner), "_adaptiveStateSendRateHz");
            if (new[] { _performanceRunnerWorld, _performanceStates, _performanceStateWorld, _performanceObjects,
                _performanceTargets, _performanceChecks, _performanceMismatches, _performanceRepairs,
                _performanceReceiveState, _performanceQueue, _performanceSocket, _performanceViews,
                _performanceViewApplication, _performanceViewRecord, _performanceRecordVersion, _performancePending,
                _performanceDeferred, _performanceVerified, _performanceSendPending, _performancePendingOrder,
                _performancePendingStates, _performanceAdaptiveRate }.Any(f => f == null))
                throw new MissingFieldException("Pinned production observer field layout differs");
            for (int i = 0; i < PerformanceMethods.Length; i++) _performanceMethodAvailable[i] = AccessTools.Method(native, PerformanceMethods[i]) != null;
            if (mode == "full" && (methods || udp))
            {
                _performanceHarmony = new Harmony(PerformanceHarmonyId);
                try
                {
                    if (methods)
                    {
                        string[] prefixes = { nameof(PerformanceUpdatePrefix), nameof(PerformanceApplyPrefix),
                            nameof(PerformanceMatchesPrefix), nameof(PerformanceTryPrefix), nameof(PerformanceViewsPrefix) };
                        for (int i = 0; i < PerformanceMethods.Length; i++)
                            if (_performanceMethodAvailable[i])
                                _performanceHarmony.Patch(AccessTools.Method(native, PerformanceMethods[i]),
                                    prefix: new HarmonyMethod(typeof(RuntimeProbe), prefixes[i]),
                                    finalizer: new HarmonyMethod(typeof(RuntimeProbe), nameof(PerformanceMethodFinalizer)));
                    }
                    if (udp)
                    {
                        var send1 = AccessTools.Method(typeof(DirectUdpTransport), "SendRawTo", new[] { typeof(byte[]), typeof(IPEndPoint) });
                        var send2 = AccessTools.Method(typeof(DirectUdpTransport), "SendRawTo", new[] { typeof(byte[]), typeof(int), typeof(int), typeof(IPEndPoint) });
                        var transpiler = new HarmonyMethod(typeof(RuntimeProbe), nameof(PerformanceSendTranspiler));
                        _performanceHarmony.Patch(send1, transpiler: transpiler);
                        _performanceHarmony.Patch(send2, transpiler: transpiler);
                        _performanceHarmony.Patch(AccessTools.Method(_performanceQueue.FieldType, "TryEnqueue"),
                            prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(PerformanceIngressPrefix)),
                            finalizer: new HarmonyMethod(typeof(RuntimeProbe), nameof(PerformanceIngressFinalizer)));
                    }
                }
                catch
                {
                    _performanceHarmony.UnpatchSelf(); _performanceHarmony = null;
                    throw;
                }
            }
            _performanceMode = mode;
            _performanceMethodsEnabled = mode == "full" && methods;
            _performanceUdpEnabled = mode == "full" && udp;
            _performanceCountsEnabled = mode == "full" && counts;
        }

        private void TickPerformance()
        {
            var window = _performanceWindow;
            if (window == null || window.Frozen) return;
            long entered = Stopwatch.GetTimestamp();
            if (window.Armed)
            {
                if (entered < window.ArmDeadline) return;
                // Baselines and binding happen before the actual measurement start.
                window.Thread = Thread.CurrentThread.ManagedThreadId;
                window.World = _runner == null ? null : _performanceRunnerWorld?.GetValue(_runner);
                var connection = Read(_runner, "_connection") as ConnectionManager;
                window.Transport = connection?.Transport as DirectUdpTransport;
                window.SendClient = window.Transport == null ? null : _performanceSocket?.GetValue(window.Transport);
                var state = window.Transport == null ? null : _performanceReceiveState?.GetValue(window.Transport);
                window.Queue = state == null ? null : _performanceQueue?.GetValue(state);
                if (window.Mode == "full") window.Before = ReadPerformanceSample(window);
                window.BoundaryStart = PerformanceBoundary();
                window.UtcStart = DateTime.UtcNow.ToString("o");
                window.Start = Stopwatch.GetTimestamp();
                window.Deadline = window.Start + PerformanceTicks(window.Seconds);
                window.NextCounts = window.Start + PerformanceTicks(window.CountEvery);
                window.Armed = false; window.Running = true; window.Accepting = true;
                _performanceActive = window;
                // Exclude arm command/baseline and the first partial interval.
                window.LastFrame = window.Start;
                return;
            }
            if (!window.Running) return;
            if (entered >= window.Deadline) { FreezePerformance(entered, "duration"); return; }
            if (window.Mode == "off") return; // Deadline gate only; no observer metrics.
            if (window.LastFrame != window.Start) window.Intervals.Add(entered - window.LastFrame);
            else window.FirstFrame = entered;
            window.LastFrame = entered;
            window.UpdateTicks++;
            if (window.Mode == "full" && entered >= window.NextCounts)
            {
                var sample = ReadPerformanceSample(window);
                sample.OffsetTicks = entered - window.Start;
                var previous = window.LowRateStored == 0 ? window.Before : window.LowRate[window.LowRateStored - 1];
                if (PerformanceCounterReset(previous, sample)) window.CounterResetObserved = true;
                if (sample.WorldChanged || sample.QueueChanged) window.ScopeChangedObserved = true;
                window.LowRateObserved++;
                if (window.LowRateStored < window.LowRate.Length) window.LowRate[window.LowRateStored++] = sample;
                else window.LowRateOverflow++;
                // Missed sampling opportunities are reported, never replayed in a burst.
                long period = PerformanceTicks(window.CountEvery);
                long steps = (entered - window.NextCounts) / period + 1;
                window.LowRateMissed += steps - 1;
                window.NextCounts += steps * period;
            }
            window.TickSelfTicks += Stopwatch.GetTimestamp() - entered;
        }

        // Parent wires this into this probe's local FixedUpdate, once per Unity fixed step.
        private void TickPerformanceFixed()
        {
            var window = _performanceActive;
            if (window == null || window.Mode == "off") return;
            long entered = Stopwatch.GetTimestamp();
            if (window.Accepting && entered >= window.Start && entered < window.Deadline)
            { window.FixedTicks++; window.FixedSelfTicks += Stopwatch.GetTimestamp() - entered; }
        }

        private void FreezePerformance(long now, string reason)
        {
            var window = _performanceWindow;
            if (window == null || window.Frozen) return;
            lock (window.Gate)
            {
                window.Accepting = false;
                _performanceActive = null;
                window.StopObserved = now;
                window.End = window.Running ? Math.Min(now, window.Deadline) : 0;
                window.Armed = false; window.Running = false; window.Frozen = true; window.StopReason = reason;
            }
            if (window.Start > 0 && window.Mode == "full")
            {
                window.After = ReadPerformanceSample(window);
                if (PerformanceCounterReset(window.LowRateStored == 0 ? window.Before : window.LowRate[window.LowRateStored - 1], window.After))
                    window.CounterResetObserved = true;
                if (window.After.WorldChanged || window.After.QueueChanged) window.ScopeChangedObserved = true;
            }
            if (window.Start > 0) window.BoundaryEnd = PerformanceBoundary();
            window.UtcStopObserved = DateTime.UtcNow.ToString("o");
        }

        private object PerformanceBoundary()
        {
            var session = Read(_runner, "_activeSession") as GameSession;
            return new { clockTicks = Stopwatch.GetTimestamp(), frame = Time.frameCount,
                simulationTime = Time.time, fixedTime = Time.fixedTime, fixedDeltaTime = Time.fixedDeltaTime,
                timeScale = Time.timeScale, requestedCap = _testFrameRate, actualCap = Application.targetFrameRate,
                nativeCapBeforeProbeOverride = _performancePreOverrideCap,
                session = session?.SessionId, match = session?.MatchId, state = session?.StateMachine.CurrentState.ToString(),
                workload = PerformanceWorkloadSample() };
        }

        private PerformanceSample ReadPerformanceSample(PerformanceWindow window)
        {
            long started = Stopwatch.GetTimestamp();
            var result = new PerformanceSample { OffsetTicks = window.Start == 0 ? 0 : started - window.Start,
                GameObjects = -1, Aircraft = -1, ActiveBullets = -1, BulletObjects = -1,
                Flares = -1, Chaff = -1, Munitions = -1, WorldRecords = -1, RegisteredTargets = -1,
                NativeChecks = -1, NativeMismatches = -1, NativeRepairs = -1 };
            try
            {
                result.ManagedBytes = GC.GetTotalMemory(false);
                result.SimulationRate = Time.timeScale; result.SimulationTime = Time.time;
                result.FixedTime = Time.fixedTime; result.FixedDeltaTime = Time.fixedDeltaTime;
                result.RequestedCap = _testFrameRate; result.ActualTargetCap = Application.targetFrameRate;
                result.AdaptiveStateSendRateHz = _runner == null ? -1 : (float)_performanceAdaptiveRate.GetValue(_runner);
                result.Gc0 = GC.CollectionCount(0); result.Gc1 = GC.CollectionCount(Math.Min(1, GC.MaxGeneration));
                result.Gc2 = GC.CollectionCount(Math.Min(2, GC.MaxGeneration));
                var world = _runner == null ? null : _performanceRunnerWorld.GetValue(_runner);
                result.WorldChanged = !ReferenceEquals(world, window.World);
                if (world != null)
                {
                    result.NativeChecks = (long)_performanceChecks.GetValue(world);
                    result.NativeMismatches = (long)_performanceMismatches.GetValue(world);
                    result.NativeRepairs = (long)_performanceRepairs.GetValue(world);
                    result.RegisteredTargets = ((IDictionary)_performanceTargets.GetValue(world)).Count;
                    var states = _performanceStates.GetValue(world);
                    var records = states == null ? null : _performanceStateWorld.GetValue(states);
                    if (records != null) result.WorldRecords = ((IDictionary)_performanceObjects.GetValue(records)).Count;
                    var views = (IDictionary)_performanceViews.GetValue(world);
                    result.Views = views.Count;
                    foreach (DictionaryEntry pair in views)
                    {
                        object application = _performanceViewApplication.GetValue(pair.Value);
                        object record = _performanceViewRecord.GetValue(pair.Value);
                        if (application == null || record == null) { result.MissingViewReceipts++; continue; }
                        if ((bool)_performancePending.GetValue(application)) result.PendingViews++;
                        if ((bool)_performanceDeferred.GetValue(application)) result.DeferredViews++;
                        if ((uint)_performanceRecordVersion.GetValue(record) != (uint)_performanceVerified.GetValue(application)) result.UnverifiedVersionViews++;
                    }
                    if (states != null)
                        foreach (DictionaryEntry pair in (IDictionary)_performanceSendPending.GetValue(states))
                        {
                            result.PendingPeers++;
                            result.PendingSendOrder += ((ICollection)_performancePendingOrder.GetValue(pair.Value)).Count;
                            result.PendingSendStates += ((IDictionary)_performancePendingStates.GetValue(pair.Value)).Count;
                        }
                }
                if (window.NativeCounts)
                {
                    // Unity returns allocated arrays: low rate only; timed, never hidden from the memory series.
                    result.GameObjects = UnityEngine.Object.FindObjectsByType<GameObject>(FindObjectsSortMode.None).Length;
                    result.Aircraft = UnityEngine.Object.FindObjectsByType<UniAircraft>(FindObjectsSortMode.None).Length;
                    var bullets = UnityEngine.Object.FindObjectsByType<Bullet2>(FindObjectsSortMode.None);
                    result.BulletObjects = bullets.Length; result.ActiveBullets = 0;
                    for (int i = 0; i < bullets.Length; i++) if (bullets[i] != null && bullets[i].IsActive) result.ActiveBullets++;
                    result.Flares = UnityEngine.Object.FindObjectsByType<Falcon.Targeting.Flare>(FindObjectsSortMode.None).Length;
                    result.Chaff = UnityEngine.Object.FindObjectsByType<Falcon.Targeting.Chaff>(FindObjectsSortMode.None).Length;
                    result.Munitions = Falcon.Stores.Munition.LaunchedMunitions.Count;
                }
                if (window.Transport != null)
                {
                    var state = _performanceReceiveState.GetValue(window.Transport);
                    result.QueueChanged = !ReferenceEquals(state == null ? null : _performanceQueue.GetValue(state), window.Queue);
                }
                result.Workload = PerformanceWorkloadSample();
            }
            catch (Exception ex)
            {
                result.Error = ex.GetType().FullName + ": " + ex.Message;
                window.SnapshotErrors++;
            }
            result.SelfTicks = Stopwatch.GetTimestamp() - started;
            return result;
        }

        private static bool PerformanceCounterReset(PerformanceSample before, PerformanceSample after) =>
            before.NativeChecks >= 0 && after.NativeChecks >= 0 && (after.NativeChecks < before.NativeChecks
                || after.NativeMismatches < before.NativeMismatches || after.NativeRepairs < before.NativeRepairs);

        private struct PerformanceMethodState
        {
            internal PerformanceWindow Window;
            internal long Start;
            internal int Index, Depth;
        }

        private static void PerformanceUpdatePrefix(object __instance, out PerformanceMethodState __state) => PerformanceMethodBegin(__instance, 0, out __state);
        private static void PerformanceApplyPrefix(object __instance, out PerformanceMethodState __state) => PerformanceMethodBegin(__instance, 1, out __state);
        private static void PerformanceMatchesPrefix(object __instance, out PerformanceMethodState __state) => PerformanceMethodBegin(__instance, 2, out __state);
        private static void PerformanceTryPrefix(object __instance, out PerformanceMethodState __state) => PerformanceMethodBegin(__instance, 3, out __state);
        private static void PerformanceViewsPrefix(object __instance, out PerformanceMethodState __state) => PerformanceMethodBegin(__instance, 4, out __state);

        private static void PerformanceMethodBegin(object instance, int index, out PerformanceMethodState state)
        {
            state = default;
            var window = _performanceActive;
            if (window == null || !window.Methods || !ReferenceEquals(instance, window.World)) return;
            long entered = Stopwatch.GetTimestamp();
            if (!window.Accepting || entered < window.Start || entered >= window.Deadline) return;
            if (Thread.CurrentThread.ManagedThreadId != window.Thread)
            { Interlocked.Increment(ref window.MethodOtherThread); return; }
            state.Window = window; state.Index = index; state.Depth = ++_performanceDepth;
            window.MethodStarted[index]++;
            if (state.Depth > window.MaximumDepth) window.MaximumDepth = state.Depth;
            state.Start = Stopwatch.GetTimestamp();
            window.MethodSelfTicks += state.Start - entered;
        }

        // Harmony finalizers run for normal and exceptional exits. Returning the same exception preserves behavior.
        private static Exception PerformanceMethodFinalizer(Exception __exception, ref PerformanceMethodState __state)
        {
            var window = __state.Window;
            if (window == null) return __exception;
            long ended = Stopwatch.GetTimestamp();
            _performanceDepth--;
            __state.Window = null; // Protect against accidental repeated finalizer execution.
            if (__exception != null) window.MethodExceptions[__state.Index]++;
            if (window.Accepting && ended < window.Deadline)
            {
                window.MethodMetrics[__state.Index].Add(ended - __state.Start);
                if (__state.Depth > 1) window.MethodNested[__state.Index]++;
            }
            else window.MethodBoundaryCrossings[__state.Index]++;
            window.MethodSelfTicks += Stopwatch.GetTimestamp() - ended;
            return __exception;
        }

        private static IEnumerable<CodeInstruction> PerformanceSendTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (__originalMethod.GetMethodBody().LocalVariables.Count == 0
                || __originalMethod.GetMethodBody().LocalVariables[0].LocalType != typeof(UdpClient))
                throw new InvalidOperationException("Pinned SendRawTo captured socket local differs");
            var udpSend = typeof(UdpClient).GetMethod("Send", new[] { typeof(byte[]), typeof(int), typeof(IPEndPoint) });
            var socketSend = typeof(Socket).GetMethod("SendTo", new[] { typeof(byte[]), typeof(int), typeof(int), typeof(SocketFlags), typeof(EndPoint) });
            int matches = 0;
            foreach (var instruction in instructions)
            {
                yield return instruction;
                var called = instruction.operand as MethodInfo;
                if ((instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) || called == null) continue;
                if (called != udpSend && called != socketSend) continue;
                if (called.ReturnType != typeof(int)) throw new InvalidOperationException("Unexpected UDP send return type");
                matches++;
                // Returned byte count exists only after a successful socket call. Existing pop and catch remain intact.
                yield return new CodeInstruction(OpCodes.Dup);
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldloc_0);
                yield return new CodeInstruction(OpCodes.Call, typeof(RuntimeProbe).GetMethod(nameof(PerformanceSent), BindingFlags.Static | BindingFlags.NonPublic));
            }
            if (matches != 1) throw new InvalidOperationException("Expected exactly one socket send call per SendRawTo overload");
        }

        private static void PerformanceSent(int bytes, object transport, UdpClient client)
        {
            var window = _performanceActive;
            if (window == null || !window.Udp || !ReferenceEquals(transport, window.Transport)) return;
            long entered = Stopwatch.GetTimestamp();
            lock (window.Gate)
            {
                if (!window.Accepting || entered < window.Start || entered >= window.Deadline) return;
                if (!ReferenceEquals(client, window.SendClient)) { window.ForeignSocketSends++; return; }
                window.SentDatagrams++; window.SentBytes += bytes;
                window.UdpSelfTicks += Stopwatch.GetTimestamp() - entered;
            }
        }

        private struct PerformanceIngressState
        {
            internal PerformanceWindow Window;
        }

        private static void PerformanceIngressPrefix(object __instance, byte[] __1, out PerformanceIngressState __state)
        {
            __state = default;
            var window = _performanceActive;
            if (window == null || !window.Udp || !ReferenceEquals(__instance, window.Queue)) return;
            long entered = Stopwatch.GetTimestamp();
            lock (window.Gate)
            {
                if (!window.Accepting || entered < window.Start || entered >= window.Deadline) return;
                window.ReceivedDatagrams++; window.ReceivedBytes += __1?.Length ?? 0;
                if (__1 == null) window.NullIngress++;
                window.IngressPending++;
                __state.Window = window;
                window.UdpSelfTicks += Stopwatch.GetTimestamp() - entered;
            }
        }

        private static Exception PerformanceIngressFinalizer(bool __result, Exception __exception, ref PerformanceIngressState __state)
        {
            var window = __state.Window;
            if (window == null) return __exception;
            __state.Window = null;
            long entered = Stopwatch.GetTimestamp();
            lock (window.Gate)
            {
                // A boundary-spanning enqueue stays pending in the frozen report; no post-freeze mutation.
                if (!window.Accepting) return __exception;
                window.IngressPending--;
                if (__exception != null) window.IngressExceptions++;
                else if (__result) window.IngressAccepted++;
                else window.IngressRejected++;
                window.UdpSelfTicks += Stopwatch.GetTimestamp() - entered;
            }
            return __exception;
        }

        private static long PerformanceTicks(double seconds) => (long)(seconds * Stopwatch.Frequency);
        private static double PerformanceMs(long ticks) => ticks * (1000d / Stopwatch.Frequency);

        private sealed class PerformanceSamples
        {
            internal readonly long[] Values;
            internal long Observed, Total, Minimum = long.MaxValue, Maximum;
            internal int Stored;
            internal PerformanceSamples(int capacity) { Values = new long[capacity]; }
            internal void Add(long value)
            {
                Observed++; Total += value;
                if (value < Minimum) Minimum = value;
                if (value > Maximum) Maximum = value;
                if (Stored < Values.Length) Values[Stored++] = value;
            }
            internal object Report()
            {
                var sorted = new long[Stored]; Array.Copy(Values, sorted, Stored); Array.Sort(sorted);
                return new { observed = Observed, stored = Stored, capacity = Values.Length, overflow = Observed - Stored,
                    coverage = Observed == 0 ? 0 : Stored / (double)Observed,
                    quantileMethod = "nearest rank, retained prefix only if overflow; no filtering",
                    totalMs = PerformanceMs(Total), meanMs = Observed == 0 ? (double?)null : PerformanceMs(Total) / Observed,
                    minMs = Observed == 0 ? (double?)null : PerformanceMs(Minimum), maxMs = PerformanceMs(Maximum),
                    p50 = Quantile(sorted, .5), p95 = Quantile(sorted, .95), p99 = Quantile(sorted, .99) };
            }
            private static double? Quantile(long[] sorted, double q) => sorted.Length == 0 ? (double?)null
                : PerformanceMs(sorted[(int)Math.Ceiling(q * sorted.Length) - 1]);
        }

        // 64 mantissa buckets per power of two. Exact sums/min/max; quantiles are bounded intervals.
        private sealed class PerformanceHistogram
        {
            internal readonly long[] Bins = new long[4096];
            internal long Count, Total, Minimum = long.MaxValue, Maximum;
            internal void Add(long ticks)
            {
                if (ticks < 0) throw new ArgumentOutOfRangeException(nameof(ticks));
                Count++; Total += ticks; Minimum = Math.Min(Minimum, ticks); Maximum = Math.Max(Maximum, ticks);
                Bins[Bucket(ticks)]++;
            }
            private static int Bucket(long ticks)
            {
                if (ticks < 64) return (int)ticks;
                ulong n = (ulong)ticks; int exponent = 0;
                if (n >= 1UL << 32) { n >>= 32; exponent += 32; }
                if (n >= 1UL << 16) { n >>= 16; exponent += 16; }
                if (n >= 1UL << 8) { n >>= 8; exponent += 8; }
                if (n >= 1UL << 4) { n >>= 4; exponent += 4; }
                if (n >= 1UL << 2) { n >>= 2; exponent += 2; }
                if (n >= 1UL << 1) exponent++;
                return (exponent - 6) * 64 + (int)((ulong)ticks >> (exponent - 6));
            }
            private object Quantile(double q)
            {
                if (Count == 0) return null;
                long rank = (long)Math.Ceiling(Count * q), cumulative = 0;
                for (int i = 0; i < Bins.Length; i++)
                {
                    cumulative += Bins[i]; if (cumulative < rank) continue;
                    long lower = i < 64 ? i : (long)(64 + i % 64) << (i / 64 - 1);
                    long upper = i < 64 ? i : lower | ((1L << (i / 64 - 1)) - 1);
                    return new { lowerMs = PerformanceMs(lower), upperMs = PerformanceMs(upper), rank };
                }
                throw new InvalidOperationException("Histogram count mismatch");
            }
            internal object Report() => new { count = Count, overflow = 0, coverage = 1d,
                quantileMethod = "nearest rank histogram interval; 64 buckets per power of two, <=1/64 relative width",
                totalMs = PerformanceMs(Total), meanMs = Count == 0 ? (double?)null : PerformanceMs(Total) / Count,
                minMs = Count == 0 ? (double?)null : PerformanceMs(Minimum), maxMs = PerformanceMs(Maximum),
                p50 = Quantile(.5), p95 = Quantile(.95), p99 = Quantile(.99) };
        }

        private struct PerformanceSample
        {
            public long OffsetTicks, SelfTicks, ManagedBytes, NativeChecks, NativeMismatches, NativeRepairs;
            public int Gc0, Gc1, Gc2, GameObjects, Aircraft, BulletObjects, ActiveBullets, Flares, Chaff, Munitions, WorldRecords, RegisteredTargets;
            public float SimulationRate, SimulationTime, FixedTime, FixedDeltaTime;
            public float AdaptiveStateSendRateHz;
            public int RequestedCap, ActualTargetCap;
            public int Views, PendingViews, DeferredViews, UnverifiedVersionViews, MissingViewReceipts, PendingPeers, PendingSendOrder, PendingSendStates;
            public object Workload;
            public bool WorldChanged, QueueChanged;
            public string Error;
        }

        private sealed class PerformanceWindow
        {
            internal readonly object Gate = new object();
            internal readonly long Generation;
            internal readonly string Label, Mode;
            internal readonly double Seconds, CountEvery;
            internal readonly bool Methods, Udp, NativeCounts;
            internal readonly bool[] Available;
            internal readonly PerformanceSamples Intervals;
            internal readonly PerformanceHistogram[] MethodMetrics = new PerformanceHistogram[PerformanceMethods.Length];
            internal readonly long[] MethodStarted = new long[PerformanceMethods.Length], MethodNested = new long[PerformanceMethods.Length], MethodExceptions = new long[PerformanceMethods.Length], MethodBoundaryCrossings = new long[PerformanceMethods.Length];
            internal readonly PerformanceSample[] LowRate;
            internal PerformanceSample Before, After;
            internal bool Armed, Running, Frozen, CounterResetObserved, ScopeChangedObserved;
            internal volatile bool Accepting;
            internal object World, Transport, Queue, SendClient;
            internal string UtcStart, UtcStopObserved, StopReason;
            internal object BoundaryStart, BoundaryEnd;
            internal long ArmedAt, ArmDeadline, Start, Deadline, End, StopObserved, NextCounts, FirstFrame, LastFrame;
            internal long UpdateTicks, FixedTicks, FixedSelfTicks, TickSelfTicks, MethodSelfTicks, UdpSelfTicks, MethodOtherThread;
            internal long SentDatagrams, SentBytes, ReceivedDatagrams, ReceivedBytes, NullIngress;
            internal long IngressAccepted, IngressRejected, IngressExceptions, IngressPending;
            internal long ForeignSocketSends;
            internal long LowRateObserved, LowRateOverflow, LowRateMissed;
            internal int Thread, LowRateStored, SnapshotErrors, MaximumDepth;
            internal PerformanceWindow(long generation, string label, string mode, double seconds, double every,
                int capacity, bool methods, bool udp, bool nativeCounts, bool[] available)
            {
                Generation = generation; Label = label; Mode = mode; Seconds = seconds; CountEvery = every;
                Methods = methods; Udp = udp; NativeCounts = nativeCounts; Available = (bool[])available.Clone();
                Intervals = new PerformanceSamples(mode == "off" ? 0 : capacity);
                LowRate = new PerformanceSample[mode == "full" ? (int)Math.Ceiling(seconds / every) + 2 : 0];
                for (int i = 0; i < PerformanceMethods.Length; i++) MethodMetrics[i] = new PerformanceHistogram();
            }
        }

        private object PerformanceReport(PerformanceWindow window)
        {
            var timings = new Dictionary<string, object>();
            for (int i = 0; i < PerformanceMethods.Length; i++) timings[PerformanceMethods[i]] = new {
                available = window.Available[i], enabled = window.Methods && window.Available[i],
                started = window.MethodStarted[i], nestedCalls = window.MethodNested[i],
                escapedExceptions = window.MethodExceptions[i], boundaryCrossings = window.MethodBoundaryCrossings[i],
                timingMs = window.MethodMetrics[i].Report()
            };
            return new {
                schemaVersion = 1, label = window.Label, generation = window.Generation, mode = window.Mode,
                frozen = window.Frozen, reason = window.StopReason, productionSha256 = _performanceHash,
                expectedProductionSha256 = _performanceExpectedHash, networkRevision = 11,
                stopwatchFrequency = Stopwatch.Frequency, stopwatchHighResolution = Stopwatch.IsHighResolution,
                utcStart = window.UtcStart, utcStopObserved = window.UtcStopObserved,
                startTicks = window.Start, endTicks = window.End, freezeObservedTicks = window.StopObserved,
                requestedSeconds = window.Seconds, measuredSeconds = window.Start == 0 ? 0 : (window.End - window.Start) / (double)Stopwatch.Frequency,
                startDelayObservedMs = window.Start == 0 ? (double?)null : PerformanceMs(window.Start - window.ArmedAt),
                freezeLagMs = window.End == 0 ? (double?)null : PerformanceMs(window.StopObserved - window.End),
                requestedFrameRate = _testFrameRate, actualTargetFrameRate = Application.targetFrameRate,
                boundaryStart = window.BoundaryStart, boundaryEnd = window.BoundaryEnd,
                boundaryScope = "Passive endpoint readings outside the timed window, also in off mode. Endpoint clockTicks expose read skew; frame/simulation advances characterize achieved pacing without per-frame off-mode metrics.",
                batchMode = Application.isBatchMode, graphics = SystemInfo.graphicsDeviceType.ToString(),
                frameIntervalMs = window.Intervals.Report(), updateTicks = window.UpdateTicks, fixedUpdateTicks = window.FixedTicks,
                fixedUpdateBoundary = "This probe's FixedUpdate callbacks, one per Unity fixed step; not per-aircraft native calls. Disabled in off mode.",
                firstFrameOffsetMs = window.FirstFrame == 0 ? (double?)null : PerformanceMs(window.FirstFrame - window.Start),
                lastFrameOffsetMs = window.LastFrame == 0 ? (double?)null : PerformanceMs(window.LastFrame - window.Start),
                timings, maximumTimedNestingDepth = window.MaximumDepth, methodOtherThreadCalls = window.MethodOtherThread,
                methodTimingBoundary = "Prefix-exit to finalizer-entry inclusive wall time, other Harmony hooks may be included. Update contains UpdateNativeViews/ApplyAndVerify which contains TryApply. Nested costs overlap; never sum them. Boundary-crossing calls excluded and counted; internal swallowed exceptions remain internal.",
                udp = new { enabled = window.Udp, transportBound = window.Transport != null, queueBound = window.Queue != null,
                    sentDatagrams = window.SentDatagrams, sentPayloadBytes = window.SentBytes,
                    receivedDatagrams = window.ReceivedDatagrams, receivedPayloadBytes = window.ReceivedBytes,
                    ingressAccepted = window.IngressAccepted, ingressRejected = window.IngressRejected,
                    ingressExceptions = window.IngressExceptions, ingressPendingAtFreeze = window.IngressPending,
                    nullIngress = window.NullIngress,
                    foreignSocketSends = window.ForeignSocketSends,
                    boundary = "Send: actual successful UdpClient.Send/Socket.SendTo return bytes. Receive: current bound ReceiveState.Queue.TryEnqueue entry, before validation/admission, includes rejection. Includes transport headers/control/retries/fragments; excludes UDP/IP headers. Socket success does not establish remote delivery. Counters bind one transport and queue; replacements require a new window." },
                lowRate = new { enabled = window.Mode == "full", nativeCounts = window.NativeCounts, periodSeconds = window.CountEvery,
                    observed = window.LowRateObserved, stored = window.LowRateStored, capacity = window.LowRate.Length,
                    overflow = window.LowRateOverflow, missedPeriods = window.LowRateMissed, errors = window.SnapshotErrors,
                    before = window.Mode == "full" ? (object)window.Before : null,
                    after = window.Mode == "full" ? (object)window.After : null,
                    samples = window.LowRate.Take(window.LowRateStored).ToArray(),
                    countBoundary = "Active loaded Unity objects via FindObjectsByType (inactive excluded); active bullets subset; launched munition registry; canonical record dictionary and registered target dictionary. Counts do not imply ready/verified replicas." },
                nativeDeltas = window.Mode == "full" ? new {
                    checks = window.After.NativeChecks - window.Before.NativeChecks,
                    mismatches = window.After.NativeMismatches - window.Before.NativeMismatches,
                    repairs = window.After.NativeRepairs - window.Before.NativeRepairs,
                    valid = window.Before.Error == null && window.After.Error == null && window.Before.NativeChecks >= 0
                        && !window.ScopeChangedObserved && !window.CounterResetObserved && window.After.NativeChecks >= window.Before.NativeChecks
                        && window.After.NativeMismatches >= window.Before.NativeMismatches && window.After.NativeRepairs >= window.Before.NativeRepairs,
                    resetObserved = window.CounterResetObserved, scopeChangedObserved = window.ScopeChangedObserved,
                    boundary = "Raw counter endpoint differences; reset/replacement can invalidate. Low-rate detection cannot rule out a reset between samples that catches up before the next sample. End sample occurs after freeze; offsets expose boundary skew." } : null,
                observerSelf = new { tickMs = PerformanceMs(window.TickSelfTicks), fixedTickMs = PerformanceMs(window.FixedSelfTicks), methodRecorderMs = PerformanceMs(window.MethodSelfTicks),
                    udpRecorderMs = PerformanceMs(window.UdpSelfTicks),
                    boundary = "Partial self-time only: Tick includes in-window low-rate scans; method/UDP recorders exclude some clock/dispatch/lock-exit costs. Nested recorder cost also appears inside parent method time; never subtract blindly. Baseline/final scan SelfTicks are outside timed window. Existing probe/isolation/workload overhead is separate. Off retains only per-Tick lifecycle/deadline clock gate." },
                memoryLimits = "GC.GetTotalMemory(false) is runtime managed-heap estimate, not allocations or process/native memory; does not force GC. Mono generation counters may alias/return no useful progress. No allocation rate, leak, GC pause, rendered FPS, or Internet performance inferred.",
                exclusions = "No latency outliers or errors filtered. Read full Unity/BepInEx logs and retained runtime_faults separately; timing finalizers count only escaped exceptions. Observer errors retained in low-rate samples. Commands/status polling and native scans affect the process; compare off/interval/full under the same workload."
            };
        }
    }
}
