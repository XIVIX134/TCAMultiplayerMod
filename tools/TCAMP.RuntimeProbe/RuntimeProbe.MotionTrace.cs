using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Transport;
using UnityEngine;

namespace TCAMP.RuntimeProbe
{
    // Opt-in diagnostic observer. Parent wires only the command and shutdown. No tick wiring required.
    // All game-facing reads are on the command's main thread. No simulation/repair method is invoked here.
    public sealed partial class RuntimeProbe
    {
        private const string MtHarmonyId = "com.tcamp.runtimeprobe.motiontrace.r1";
        private const int MtCapacity = 65536, MtBoundaryCapacity = 1024, MtPoseCapacity = 8192;
        private static volatile MtWindow _mtActive;
        private MtWindow _mtWindow;
        private Harmony _mtHarmony;

        private enum MtHook { Update, Fixed, Schedule, Capture, Submit, Changed, Queue, Encode, Decode,
            Accept, View, Apply, Adapter, AdapterInner, Add, Clear, Send, Remove, PeerLeft, Reset,
            Presentation, Interpolated }
        private enum MtStage { Update, Fixed, Schedule, Capture, Submit, Canonical, Queue, Encode, Decode,
            Accept, View, Apply, AdapterEnter, AdapterExit, AdapterInner, Interpolation, Clear, Send,
            CancelQueue, CancelView, Exception, Presentation }

        // Version is a record revision, Stream is the host-issued motion marker. SourceSequence is separate.
        // Capture/Submit keys have Actor/Stream/Version zero: these are NOT yet canonical identities.
        private struct MtKey : IEquatable<MtKey>
        {
            public ulong Session, Owner, Actor;
            public uint Match, Life, Stream, Version, TimestampBits;
            public bool Equals(MtKey b) => Session == b.Session && Match == b.Match && Owner == b.Owner
                && Actor == b.Actor && Life == b.Life && Stream == b.Stream && Version == b.Version && TimestampBits == b.TimestampBits;
            public override bool Equals(object b) => b is MtKey key && Equals(key);
            public override int GetHashCode() => Session.GetHashCode() ^ Owner.GetHashCode() ^ Actor.GetHashCode()
                ^ (int)Match ^ (int)Life ^ (int)Stream ^ (int)Version ^ (int)TimestampBits;
            internal MtKey Pose() { var k = this; k.Version = 0; return k; }
        }
        [StructLayout(LayoutKind.Explicit)] private struct MtFloat
        { [FieldOffset(0)] public float Value; [FieldOffset(0)] public uint Bits; }
        private static uint MtBits(float v) => new MtFloat { Value = v }.Bits;
        private struct MtEvent
        {
            public long Tick;
            public int Stage, Frame, FixedOrdinal, Call, Outcome, Aux;
            public ulong Peer;
            public MtKey Key, Old;
            public uint SourceSequence;
            public float Time, FixedTime, TimeScale, FixedDelta, AdaptiveHz, EffectiveHz, Value;
        }
        private struct MtPose
        {
            public long Tick;
            public int EventIndex;
            public double X, Y, Z;
            public float Qx, Qy, Qz, Qw, Vx, Vy, Vz;
        }
        private struct MtBoundary
        {
            public int Kind; // 0 canonical, 1 queued, 2 view, 3 each retained remote buffer sample (Version unknown)
            public ulong Peer;
            public MtKey Key;
            public uint AppliedVersion;
            public bool Pending, Deferred;
        }
        private struct MtPresentation
        {
            public long Tick;
            public MtKey LatestCanonical; // label only; returned sample is an interpolation, not this pose
            public int Frame, FixedOrdinal, Mode;
            public float LocalTime, RenderTime, Lead, Extrapolation, ClockRate, ClockError, TimeScale;
            public uint ReturnedTimestampBits;
            public bool HasReturn, HasBody, Completed;
            public MtPose Returned, Body;
            public double OriginX, OriginY, OriginZ;
        }
        private struct MtCall
        {
            internal MtWindow W;
            internal MtHook Hook;
            internal MtKey Key, Old, PreviousAdapter;
            internal object Target;
            internal ulong Peer;
            internal int Id, PreviousCall, BeforeAdds, DroppedOld, DroppedBad, Head, Count, PresentationIndex;
            internal int Metadata;
            internal uint Sequence;
            internal float Value;
        }
        private sealed class MtWindow
        {
            internal RuntimeProbe Observer;
            internal GameSession Session;
            internal object Runner, Native, Channel, World, Remotes, Connection, Reader;
            internal MtLayout L;
            internal readonly Dictionary<MethodBase, MtHook> Hooks = new Dictionary<MethodBase, MtHook>();
            internal readonly List<string> Coverage = new List<string>(), Unsupported = new List<string>();
            internal readonly MtEvent[] Events;
            internal readonly long[] TotalEventsByStage = new long[(int)MtStage.Presentation + 1];
            internal readonly MtPose[] Captures = new MtPose[MtPoseCapacity];
            internal readonly MtPresentation[] Presentations = new MtPresentation[2048];
            internal readonly MtBoundary[] Before = new MtBoundary[MtBoundaryCapacity], After = new MtBoundary[MtBoundaryCapacity];
            internal readonly object[] Controllers = new object[64];
            internal readonly long[] NextPresentation = new long[64];
            internal readonly long[] InterpolationModes = new long[6];
            internal long InterpolationCalls, InterpolationExceptions, InterpolationErrors, InterpolationForeignThreads, InterpolationSelfTicks;
            internal bool InterpolationDutyInstalled;
            internal readonly MtKey[] ActorKeys = new MtKey[64];
            internal long Start, Stop, Deadline, SelfTicks, Overflow, Errors, ForeignThread, OriginalExceptions;
            internal long BoundaryTicks, StartCommandEnter, StopCommandEnter, DeadlineOvershoot;
            internal int Thread, Count, CaptureCount, PresentationCount, BeforeCount, AfterCount, CallId, InFlight, FrozenInFlight, FixedOrdinal;
            internal int BoundaryOverflow, CaptureOverflow, PresentationOverflow, ParserErrors, UnmappedBuffers, MissingHooks, ActorOverflow;
            internal int CurrentCall, Adds, CurrentPresentation = -1;
            internal MtKey AdapterKey;
            internal object PresentationBuffer;
            internal byte[] EncodedBytes; // one existing frame reference, no retained raw packet dump
            internal MtKey EncodedKey;
            internal bool Running, Frozen, PresentationEnabled;
            internal ulong ScopeSession, OwnerFilter;
            internal uint ScopeMatch;
            internal string Hash, StopReason;
            internal object Summary;
            internal readonly MtQualityWindow Quality = new MtQualityWindow();

            internal MtWindow(int capacity = MtCapacity) { Events = new MtEvent[capacity]; }

            internal bool Select(MtKey key) => key.Owner != 0 && (OwnerFilter == 0 || key.Owner == OwnerFilter);
            internal void Error() { Errors++; }
        }
        // Cached managed fields only. Binding fails closed rather than silently claiming a missing metric.
        private sealed class MtLayout
        {
            internal FieldInfo RunnerWorld, RunnerConnection, RunnerReader, Adaptive, ActiveSession;
            internal FieldInfo NativeStates, NativeRemotes, ChannelWorld, Pending, PendingStates, Views, ViewRecord, ViewApplied, ViewApplication;
            internal FieldInfo AppPending, AppDeferred, WorldObjects, WorldScope, ScopeSession, ScopeMatch;
            internal FieldInfo RecordScope, RecordId, RecordVersion, RecordKind, RecordOwner, RecordLife, RecordPayload;
            internal FieldInfo Peers, PeerBuffer, PeerLife, PeerStream, PeerHasStream, PeerTime, PeerHasTime, PeerSequence, PeerHasSequence, PeerWaiting;
            internal FieldInfo BufferHead, BufferArray, ControllerBuffer, ControllerBody, ControllerOrigin;

            internal MtLayout(Assembly a)
            {
                var native = a.GetType("TCAMultiplayer.Sync.NativeWorldReplication", true);
                var channel = a.GetType("TCAMultiplayer.Sync.WorldSyncChannel", true);
                var world = a.GetType("TCAMultiplayer.Sync.ReplicatedWorld", true);
                var record = a.GetType("TCAMultiplayer.Sync.WorldRecord", true);
                var scope = a.GetType("TCAMultiplayer.Sync.WorldScope", true);
                var view = native.GetNestedType("View", BindingFlags.NonPublic);
                var peer = a.GetType("TCAMultiplayer.Sync.RemotePeerState", true);
                RunnerWorld = F(typeof(PluginRunner), "_world"); RunnerConnection = F(typeof(PluginRunner), "_connection");
                RunnerReader = F(typeof(PluginRunner), "_stateReader"); Adaptive = F(typeof(PluginRunner), "_adaptiveStateSendRateHz");
                ActiveSession = F(typeof(PluginRunner), "_activeSession");
                NativeStates = F(native, "_states"); NativeRemotes = F(native, "_remotes");
                ChannelWorld = F(channel, "World"); Pending = F(channel, "_pending");
                PendingStates = F(channel.GetNestedType("PendingPeer", BindingFlags.NonPublic), "States");
                Views = F(native, "_views"); ViewRecord = F(view, "Record"); ViewApplied = F(view, "AppliedVersion");
                ViewApplication = F(view, "Application"); AppPending = F(ViewApplication.FieldType, "Pending"); AppDeferred = F(ViewApplication.FieldType, "Deferred");
                WorldObjects = F(world, "_objects"); WorldScope = F(world, "Scope"); ScopeSession = F(scope, "Session"); ScopeMatch = F(scope, "Match");
                RecordScope = F(record, "Scope"); RecordId = F(record, "Id"); RecordVersion = F(record, "Version"); RecordKind = F(record, "Kind");
                RecordOwner = F(record, "Owner"); RecordLife = F(record, "Life"); RecordPayload = F(record, "Payload");
                Peers = F(typeof(RemoteAircraftManager), "_peers"); PeerBuffer = F(peer, "Buffer"); PeerLife = F(peer, "LifeId");
                PeerStream = F(peer, "MotionStream"); PeerHasStream = F(peer, "HasMotionStream"); PeerTime = F(peer, "LastMotionTimestamp");
                PeerHasTime = F(peer, "HasMotionTimestamp"); PeerSequence = F(peer, "LastSequenceNumber");
                PeerHasSequence = F(peer, "HasReceivedSequence"); PeerWaiting = F(peer, "IsWaitingForRespawn");
                BufferHead = F(typeof(InterpolationBuffer), "_head"); BufferArray = F(typeof(InterpolationBuffer), "_buffer");
                ControllerBuffer = F(typeof(RemoteAircraftController), "_buffer"); ControllerBody = F(typeof(RemoteAircraftController), "_rb");
                ControllerOrigin = F(typeof(RemoteAircraftController), "_originService");
            }
            internal static FieldInfo F(Type t, string n)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                return t?.GetField(n, flags) ?? t?.GetField("<" + n + ">k__BackingField", flags) ?? throw new MissingFieldException(t?.FullName, n);
            }
        }

        private object MotionTrace(GameSession session, JObject command)
        {
            long entered = Stopwatch.GetTimestamp();
            string op = (string)command["op"] ?? "status";
            if (op == "start")
            {
                if (_mtWindow?.Running == true) throw new InvalidOperationException("Stop motion trace before restarting");
                if (session == null || _runner == null || session.SessionId == 0 || session.MatchId == 0)
                    throw new InvalidOperationException("Motion trace requires a scoped native session");
                double seconds = (double?)command["seconds"] ?? 60;
                if (double.IsNaN(seconds) || seconds < 1 || seconds > 60) throw new ArgumentException("seconds must be 1..60");
                int capacity = (int?)command["capacity"] ?? MtCapacity;
                if (capacity < 8192 || capacity > 131072) throw new ArgumentException("capacity must be 8192..131072");
                string expected = (string)command["expectedProductionSha256"];
                string hash;
                using (var file = File.OpenRead(typeof(Plugin).Assembly.Location))
                using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
                if (expected == null || !string.Equals(expected, hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Supply expectedProductionSha256 matching the loaded production DLL");
                ShutdownMotionTrace();
                var w = new MtWindow(capacity) { Observer = this, Session = session, Runner = _runner, Hash = hash,
                    L = new MtLayout(typeof(Plugin).Assembly), Thread = Thread.CurrentThread.ManagedThreadId,
                    ScopeSession = session.SessionId, ScopeMatch = session.MatchId, OwnerFilter = (ulong?)command["owner"] ?? 0,
                    PresentationEnabled = (bool?)command["presentation"] ?? false, StartCommandEnter = entered };
                w.Native = w.L.RunnerWorld.GetValue(_runner) ?? throw new InvalidOperationException("Native world missing");
                w.Channel = w.L.NativeStates.GetValue(w.Native); w.World = w.L.ChannelWorld.GetValue(w.Channel);
                w.Remotes = w.L.NativeRemotes.GetValue(w.Native); w.Connection = w.L.RunnerConnection.GetValue(_runner);
                w.Reader = w.L.RunnerReader.GetValue(_runner);
                _mtWindow = w;
                try
                {
                    MtInstall(w);
                    long boundary = Stopwatch.GetTimestamp(); MtSnapshot(w, false); w.BoundaryTicks += Stopwatch.GetTimestamp() - boundary;
                    w.Start = Stopwatch.GetTimestamp(); w.Deadline = w.Start + (long)(seconds * Stopwatch.Frequency);
                    w.Running = true; _mtActive = w;
                }
                catch { ShutdownMotionTrace(); throw; }
            }
            else if (op == "stop")
            {
                if (_mtWindow == null) throw new InvalidOperationException("No motion trace window");
                _mtWindow.StopCommandEnter = entered; MtFreeze(_mtWindow, "command");
            }
            else if (op == "report")
            {
                if (_mtWindow?.Frozen != true) throw new InvalidOperationException("Stop motion trace before reporting");
                return MtReport(_mtWindow, command, entered);
            }
            else if (op != "status") throw new ArgumentException("op must be start, stop, report or status");
            return MtStatus(_mtWindow, entered);
        }
        private static object MtStatus(MtWindow w, long entered) => new {
            schemaVersion = 1, clockFrequency = Stopwatch.Frequency, commandEnterTicks = entered, commandExitTicks = Stopwatch.GetTimestamp(),
            running = w?.Running ?? false, frozen = w?.Frozen ?? false, productionSha256 = w?.Hash,
            startTicks = w?.Start ?? 0, stopTicks = w?.Stop ?? 0, deadlineTicks = w?.Deadline ?? 0,
            eventCount = w?.Count ?? 0, capacity = w?.Events.Length ?? MtCapacity, overflow = w?.Overflow ?? 0,
            observerErrors = w?.Errors ?? 0, hooks = w?.Coverage, unsupported = w?.Unsupported,
            quality = w == null ? null : MtQualityMetadata(w.Quality)
        };
        private void ShutdownMotionTrace()
        {
            if (_mtWindow?.Running == true) MtFreeze(_mtWindow, "shutdown");
            _mtActive = null;
            _mtHarmony?.UnpatchSelf(); _mtHarmony = null;
        }
        private static void MtFreeze(MtWindow w, string reason)
        {
            if (!w.Running) return;
            w.Stop = Stopwatch.GetTimestamp(); w.Running = false; _mtActive = null;
            w.StopReason = reason; w.FrozenInFlight = w.InFlight;
            w.Quality.FrozenPolicyDepth = w.Quality.PolicyDepth;
            w.DeadlineOvershoot = Math.Max(0, w.Stop - w.Deadline);
            w.EncodedBytes = null; w.PresentationBuffer = null;
            long entered = Stopwatch.GetTimestamp();
            try { MtSnapshot(w, true); } catch { w.Error(); }
            w.BoundaryTicks += Stopwatch.GetTimestamp() - entered; w.Frozen = true;
        }
        private void MtInstall(MtWindow w)
        {
            _mtHarmony = new Harmony(MtHarmonyId);
            var a = typeof(Plugin).Assembly;
            Type native = w.Native.GetType(), channel = w.Channel.GetType(), world = w.World.GetType();
            Type codec = a.GetType("TCAMultiplayer.Protocol.WorldCodec", true), record = a.GetType("TCAMultiplayer.Sync.WorldRecord", true);
            MtPatch(w, typeof(PluginRunner), "Update", MtHook.Update, Type.EmptyTypes);
            MtPatch(w, typeof(PluginRunner), "FixedUpdate", MtHook.Fixed, Type.EmptyTypes);
            MtPatch(w, typeof(PluginRunner), "ShouldSendAircraftState", MtHook.Schedule, new[] { typeof(float) });
            MtPatch(w, typeof(LocalAircraftStateReader), "ReadState", MtHook.Capture,
                new[] { typeof(Falcon.UniversalAircraft.UniAircraft), typeof(ulong), typeof(float) });
            MtPatch(w, native, "SubmitAircraft", MtHook.Submit, new[] { typeof(AircraftStatePacket) });
            MtPatch(w, channel, "OnChanged", MtHook.Changed, new[] { record });
            MtPatch(w, channel, "Queue", MtHook.Queue, new[] { typeof(ulong), record, typeof(bool) });
            MtPatch(w, codec, "Record", MtHook.Encode, new[] { record });
            MtPatch(w, codec, "ReadRecord", MtHook.Decode, new[] { typeof(byte[]) });
            MtPatch(w, world, "Accept", MtHook.Accept, new[] { record });
            MtPatch(w, native, "OnRecord", MtHook.View, new[] { record });
            MtPatch(w, native, "ApplyAndVerify", MtHook.Apply, new[] { native.GetNestedType("View", BindingFlags.NonPublic), typeof(double) });
            MtPatch(w, typeof(RemoteAircraftManager), "HandleWorldStatePacket", MtHook.Adapter,
                new[] { record, typeof(AircraftStatePacket), typeof(float?) });
            MtPatch(w, typeof(RemoteAircraftManager), "ApplyStatePacket", MtHook.AdapterInner,
                new[] { typeof(ulong), typeof(AircraftStatePacket), typeof(float?), typeof(uint?) });
            MtPatch(w, typeof(InterpolationBuffer), "AddSample", MtHook.Add, new[] { typeof(InterpolationSample) });
            MtPatch(w, typeof(InterpolationBuffer), "Clear", MtHook.Clear, Type.EmptyTypes);
            MtPatch(w, typeof(ConnectionManager), "SendUnreliable", MtHook.Send, new[] { typeof(ulong), typeof(byte[]) });
            MtPatch(w, typeof(ConnectionManager), "SendReliable", MtHook.Send, new[] { typeof(ulong), typeof(byte[]) });
            MtPatch(w, channel, "OnRemoved", MtHook.Remove, new[] { typeof(ulong) });
            MtPatch(w, channel, "OnPeerLeft", MtHook.PeerLeft, new[] { typeof(ulong) });
            MtPatch(w, channel, "Reset", MtHook.Reset, new[] { a.GetType("TCAMultiplayer.Sync.WorldScope", true) });
            if (w.PresentationEnabled)
            {
                MtPatch(w, typeof(RemoteAircraftController), "UpdateInterpolatedPose", MtHook.Presentation, new[] { typeof(float) });
                MtPatch(w, typeof(InterpolationBuffer), "GetInterpolatedState", MtHook.Interpolated, new[] { typeof(float) });
                var interpolation = typeof(InterpolationBuffer).GetMethod("GetInterpolatedState", new[] { typeof(float) });
                if (interpolation != null)
                {
                    _mtHarmony.Patch(interpolation, finalizer: new HarmonyMethod(typeof(RuntimeProbe), nameof(MtInterpolationDuty)));
                    w.InterpolationDutyInstalled = true;
                }
            }
            w.Unsupported.Add("Socket success, receive-thread offer/dequeue timestamps, reliability/fragment attribution: unsupported. Encoded-minus-received is UNEXPLAINED, not transport loss.");
            w.Unsupported.Add("Capture/Submit have no canonical actor/stream/version yet; correlate by scope/owner/life/exact timestamp, then canonical key. SourceSequence is not the host stream.");
            w.Unsupported.Add("Adapter no-add is observed; guard reasons are metadata, not inferred native readiness. Local-owner views do not feed remote interpolation.");
            w.Unsupported.Add("No native pose/readiness/repair methods are called. Presentation reads only existing return and post-call Rigidbody; renderer/camera feel and between-correction physics are unsupported.");
            w.Unsupported.Add("Self time excludes Harmony dispatch, argument boxing/allocation, JIT and GC externalities. Parent must measure observer overhead with matched controls.");
            MtInstallQuality(w);
        }
        private void MtPatch(MtWindow w, Type type, string name, MtHook hook, Type[] parameters)
        {
            var method = AccessTools.Method(type, name, parameters);
            if (method == null) { w.MissingHooks++; w.Unsupported.Add(type.Name + "." + name + ": missing exact signature"); return; }
            w.Hooks.Add(method, hook);
            _mtHarmony.Patch(method, prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(MtPrefix)),
                finalizer: new HarmonyMethod(typeof(RuntimeProbe), method.ReturnType == typeof(void) ? nameof(MtVoidFinalizer) : nameof(MtResultFinalizer)));
            w.Coverage.Add(type.Name + "." + name + " -> " + method.ReturnType.Name);
        }

        private static bool MtOwn(MtWindow w, MtHook h, object target)
        {
            switch (h)
            {
                case MtHook.Update: case MtHook.Fixed: case MtHook.Schedule: return ReferenceEquals(target, w.Runner);
                case MtHook.Capture: return ReferenceEquals(target, w.Reader);
                case MtHook.Submit: case MtHook.View: case MtHook.Apply: return ReferenceEquals(target, w.Native);
                case MtHook.Changed: case MtHook.Queue: case MtHook.Remove: case MtHook.PeerLeft: case MtHook.Reset: return ReferenceEquals(target, w.Channel);
                case MtHook.Accept: return ReferenceEquals(target, w.World);
                case MtHook.Adapter: case MtHook.AdapterInner: return ReferenceEquals(target, w.Remotes);
                case MtHook.Send: return ReferenceEquals(target, w.Connection);
                default: return true;
            }
        }
        // Void prefix never skips the original; finalizers return the SAME exception reference.
        private static void MtPrefix(MethodBase __originalMethod, object __instance, object[] __args, out MtCall __state)
        {
            __state = default;
            var w = _mtActive;
            if (w == null) return;
            if (Thread.CurrentThread.ManagedThreadId != w.Thread) { Interlocked.Increment(ref w.ForeignThread); return; }
            long entered = Stopwatch.GetTimestamp();
            try
            {
                if (!w.Hooks.TryGetValue(__originalMethod, out var hook) || !MtOwn(w, hook, __instance)) return;
                if (hook == MtHook.Update && (entered >= w.Deadline || w.Session.SessionId != w.ScopeSession || w.Session.MatchId != w.ScopeMatch
                    || !ReferenceEquals(w.L.ActiveSession.GetValue(w.Runner), w.Session)))
                { MtFreeze(w, entered >= w.Deadline ? "deadline" : "scope_changed"); return; }
                if (hook == MtHook.Reset) { MtFreeze(w, "world_reset_boundary"); return; }
                var s = new MtCall { W = w, Hook = hook, Target = __instance, Id = ++w.CallId, PresentationIndex = -1 };
                switch (hook)
                {
                    case MtHook.Update: MtEmit(w, MtStage.Update); break;
                    case MtHook.Fixed: w.FixedOrdinal++; MtEmit(w, MtStage.Fixed); break;
                    case MtHook.Schedule: s.Value = (float)__args[0]; break;
                    case MtHook.Submit:
                        var packet = (AircraftStatePacket)__args[0]; s.Key = MtSource(w, packet); s.Sequence = packet.SequenceNumber;
                        if (!w.Select(s.Key)) return;
                        MtEmit(w, MtStage.Submit, s.Key, call: s.Id, sequence: s.Sequence); break;
                    case MtHook.Queue:
                        s.Key = MtRecord(w, __args[1]); s.Peer = (ulong)__args[0]; if (!w.Select(s.Key)) return;
                        s.Old = MtQueued(w, s.Peer, s.Key.Actor); s.Metadata = (bool)__args[2] ? 1 : 0; break;
                    case MtHook.Changed: case MtHook.Encode: case MtHook.Accept: case MtHook.View: case MtHook.Adapter:
                        s.Key = MtRecord(w, __args[0]); if (!w.Select(s.Key)) return;
                        if (hook == MtHook.Changed) { MtRememberActor(w, s.Key); MtEmit(w, MtStage.Canonical, s.Key, outcome: w.Session.IsHost ? 1 : 0); }
                        if (hook == MtHook.View)
                        {
                            if (w.Session.IsHost) return;
                            s.Old = MtRecord(w, MtFieldAt(w.L.Views, w.Native, s.Key.Actor, w.L.ViewRecord));
                        }
                        if (hook == MtHook.Adapter)
                        {
                            s.PreviousAdapter = w.AdapterKey; s.PreviousCall = w.CurrentCall; s.BeforeAdds = w.Adds;
                            w.AdapterKey = s.Key; w.CurrentCall = s.Id;
                            MtEmit(w, MtStage.AdapterEnter, s.Key, call: s.Id);
                        }
                        break;
                    case MtHook.Apply:
                        s.Key = MtRecord(w, w.L.ViewRecord.GetValue(__args[0])); if (!w.Select(s.Key)) return;
                        s.Target = __args[0]; break;
                    case MtHook.AdapterInner:
                        s.Peer = (ulong)__args[0]; var p = (AircraftStatePacket)__args[1];
                        s.Key = w.AdapterKey.Owner == s.Peer ? w.AdapterKey : MtSource(w, p);
                        if (!w.Select(s.Key)) return;
                        var peer = MtAt((IDictionary)w.L.Peers.GetValue(w.Remotes), s.Peer);
                        if (peer != null)
                        {
                            s.Old = s.Key; s.Old.Version = (uint)w.L.PeerSequence.GetValue(peer);
                            s.Old.TimestampBits = MtBits((float)w.L.PeerTime.GetValue(peer)); s.Old.Stream = (uint)w.L.PeerStream.GetValue(peer);
                            s.Metadata = ((bool)w.L.PeerHasSequence.GetValue(peer) ? 1 : 0) | ((bool)w.L.PeerHasTime.GetValue(peer) ? 2 : 0)
                                | ((bool)w.L.PeerHasStream.GetValue(peer) ? 4 : 0) | ((bool)w.L.PeerWaiting.GetValue(peer) ? 8 : 0);
                        }
                        MtEmit(w, MtStage.AdapterInner, s.Key, s.Old, s.Peer, s.Id, aux: s.Metadata); break;
                    case MtHook.Add: case MtHook.Clear:
                        var buffer = (InterpolationBuffer)__instance;
                        s.Key = w.AdapterKey.Owner != 0 ? w.AdapterKey : MtBufferKey(w, buffer);
                        if (!w.Select(s.Key)) return;
                        s.DroppedOld = buffer.DroppedOutOfOrderSamples; s.DroppedBad = buffer.DroppedInvalidSamples;
                        s.Head = (int)w.L.BufferHead.GetValue(buffer); s.Count = buffer.Count;
                        if (hook == MtHook.Add)
                        {
                            var sample = (InterpolationSample)__args[0]; s.Key.TimestampBits = MtBits(sample.RemoteTimestamp);
                            s.Value = sample.LocalReceiveTime; w.Adds++;
                        }
                        break;
                    case MtHook.Send:
                        if (!ReferenceEquals(__args[1], w.EncodedBytes)) return;
                        s.Key = w.EncodedKey; s.Peer = (ulong)__args[0];
                        s.Metadata = __originalMethod.Name == "SendReliable" ? 1 : 0;
                        MtEmit(w, MtStage.Send, s.Key, peer: s.Peer, call: s.Id, aux: s.Metadata); break;
                    case MtHook.Remove: MtCancellation(w, (ulong)__args[0], 0); break;
                    case MtHook.PeerLeft: MtCancellation(w, 0, (ulong)__args[0]); break;
                    case MtHook.Presentation:
                        if (!MtBeginPresentation(w, __instance, (float)__args[0], out s.PresentationIndex)) return;
                        break;
                    case MtHook.Interpolated:
                        if (w.CurrentPresentation < 0 || !ReferenceEquals(__instance, w.PresentationBuffer)) return;
                        s.PresentationIndex = w.CurrentPresentation; break;
                }
                w.InFlight++; __state = s;
            }
            catch { w.Error(); }
            finally { if (w.Running) w.SelfTicks += Stopwatch.GetTimestamp() - entered; }
        }
        private static Exception MtVoidFinalizer(Exception __exception, MtCall __state) => MtFinish(__state, null, __exception);
        private static Exception MtResultFinalizer(object __result, Exception __exception, MtCall __state) => MtFinish(__state, __result, __exception);
        private static Exception MtFinish(MtCall s, object result, Exception error)
        {
            var w = s.W;
            if (w == null || !w.Running) return error;
            long entered = Stopwatch.GetTimestamp();
            try
            {
                w.InFlight--;
                if (error != null) { w.OriginalExceptions++; MtEmit(w, MtStage.Exception, s.Key, peer: s.Peer, call: s.Id, aux: (int)s.Hook); }
                switch (s.Hook)
                {
                    case MtHook.Schedule: MtEmit(w, MtStage.Schedule, outcome: error == null ? ((bool)result ? 1 : 0) : -1, value: s.Value); break;
                    case MtHook.Capture:
                        if (error == null)
                        {
                            var p = (AircraftStatePacket)result; var key = MtSource(w, p);
                            if (!w.Select(key)) break;
                            int i = w.Count; MtEmit(w, MtStage.Capture, key, sequence: p.SequenceNumber);
                            if (w.CaptureCount < w.Captures.Length) w.Captures[w.CaptureCount++] = MtPoseOf(p, entered, i); else w.CaptureOverflow++;
                        }
                        break;
                    case MtHook.Queue:
                        MtEmit(w, MtStage.Queue, s.Key, s.Old, s.Peer, s.Id,
                            error != null ? -1 : (MtQueued(w, s.Peer, s.Key.Actor).Equals(s.Key) ? 1 : 0), s.Metadata); break;
                    case MtHook.Encode:
                        if (error == null) { w.EncodedBytes = result as byte[]; w.EncodedKey = s.Key; MtEmit(w, MtStage.Encode, s.Key, call: s.Id); }
                        break;
                    case MtHook.Decode:
                        if (error == null && result != null) { var k = MtRecord(w, result); if (w.Select(k)) MtEmit(w, MtStage.Decode, k); } break;
                    case MtHook.Accept: MtEmit(w, MtStage.Accept, s.Key, call: s.Id, outcome: error != null ? -1 : ((bool)result ? 1 : 0)); break;
                    case MtHook.View:
                        MtEmit(w, MtStage.View, s.Key, s.Old, call: s.Id, outcome: error != null ? -1 :
                            (MtRecord(w, MtFieldAt(w.L.Views, w.Native, s.Key.Actor, w.L.ViewRecord)).Equals(s.Key) ? 1 : 0)); break;
                    case MtHook.Apply:
                        var app = w.L.ViewApplication.GetValue(s.Target);
                        int flags = ((bool)w.L.AppPending.GetValue(app) ? 1 : 0) | ((bool)w.L.AppDeferred.GetValue(app) ? 2 : 0);
                        MtEmit(w, MtStage.Apply, s.Key, call: s.Id, outcome: error != null ? -1 : ((bool)result ? 1 : 0), aux: flags); break;
                    case MtHook.Adapter:
                        MtEmit(w, MtStage.AdapterExit, s.Key, call: s.Id, outcome: error == null ? 1 : -1, aux: w.Adds - s.BeforeAdds); break;
                    case MtHook.Add:
                        var b = (InterpolationBuffer)s.Target; int head = (int)w.L.BufferHead.GetValue(b);
                        int outcome = error != null ? -1 : b.DroppedInvalidSamples != s.DroppedBad ? 3 : b.DroppedOutOfOrderSamples != s.DroppedOld ? 2
                            : head != s.Head || b.Count != s.Count ? 1 : 0;
                        MtEmit(w, MtStage.Interpolation, s.Key, call: w.CurrentCall, outcome: outcome, aux: b.Count, value: s.Value); break;
                    case MtHook.Clear: MtEmit(w, MtStage.Clear, s.Key, call: w.CurrentCall, outcome: error == null ? 1 : -1); break;
                    case MtHook.Interpolated:
                        if (error == null)
                        {
                            var p = (InterpolationSample)result; var entry = w.Presentations[s.PresentationIndex];
                            entry.HasReturn = true; entry.Returned = MtPoseOf(p, entered); entry.ReturnedTimestampBits = MtBits(p.RemoteTimestamp);
                            var buf = (InterpolationBuffer)s.Target; entry.RenderTime = buf.LastRenderTime; entry.Mode = (int)buf.LastMode;
                            entry.Lead = buf.LastBufferedLeadSeconds; entry.Extrapolation = buf.LastExtrapolationSeconds;
                            entry.ClockRate = buf.LastRenderClockRate; entry.ClockError = buf.LastRenderClockError;
                            w.Presentations[s.PresentationIndex] = entry;
                        }
                        break;
                    case MtHook.Presentation: MtEndPresentation(w, s.Target, s.PresentationIndex, error == null); break;
                }
            }
            catch { w.Error(); }
            finally
            {
                if (s.Hook == MtHook.Adapter) { w.AdapterKey = s.PreviousAdapter; w.CurrentCall = s.PreviousCall; }
                if (s.Hook == MtHook.Presentation) { w.CurrentPresentation = -1; w.PresentationBuffer = null; }
                w.SelfTicks += Stopwatch.GetTimestamp() - entered;
            }
            return error;
        }

        private static void MtEmit(MtWindow w, MtStage stage, MtKey key = default, MtKey old = default,
            ulong peer = 0, int call = 0, int outcome = 0, int aux = 0, uint sequence = 0, float value = 0)
        {
            w.TotalEventsByStage[(int)stage]++;
            if (w.Count == w.Events.Length) { w.Overflow++; return; }
            float adaptive = (float)w.L.Adaptive.GetValue(w.Runner);
            float configured = ModConfig.StateSendRateHz?.Value ?? 60;
            float effective = Math.Min(configured, adaptive);
            if (ModConfig.LowBandwidthMode?.Value ?? false) effective = Math.Min(effective, 20);
            effective = Math.Max(10, Math.Min(120, effective));
            w.Events[w.Count++] = new MtEvent { Tick = Stopwatch.GetTimestamp(), Stage = (int)stage, Key = key, Old = old,
                Peer = peer, Call = call, Outcome = outcome, Aux = aux, SourceSequence = sequence, Value = value,
                Frame = Time.frameCount, FixedOrdinal = w.FixedOrdinal, Time = Time.time, FixedTime = Time.fixedTime, TimeScale = Time.timeScale,
                FixedDelta = Time.fixedDeltaTime, AdaptiveHz = adaptive, EffectiveHz = effective };
        }
        private static MtKey MtSource(MtWindow w, AircraftStatePacket p) => new MtKey {
            Session = w.ScopeSession, Match = w.ScopeMatch, Owner = p.PlayerId,
            Life = w.Session.GetPlayer(p.PlayerId)?.LifeId ?? 0, TimestampBits = MtBits(p.Timestamp) };
        private static object MtAt(IDictionary map, object id) => map != null && map.Contains(id) ? map[id] : null;
        private static object MtFieldAt(FieldInfo table, object owner, object id, FieldInfo value)
        { var item = MtAt((IDictionary)table.GetValue(owner), id); return item == null ? null : value.GetValue(item); }
        private static MtKey MtQueued(MtWindow w, ulong peer, ulong actor)
        {
            var pending = MtAt((IDictionary)w.L.Pending.GetValue(w.Channel), peer);
            return pending == null ? default : MtRecord(w, MtAt((IDictionary)w.L.PendingStates.GetValue(pending), actor));
        }
        private static MtKey MtRecord(MtWindow w, object record)
        {
            if (record == null || Convert.ToInt32(w.L.RecordKind.GetValue(record)) != 1) return default;
            var scope = w.L.RecordScope.GetValue(record);
            var key = new MtKey { Session = (ulong)w.L.ScopeSession.GetValue(scope), Match = (uint)w.L.ScopeMatch.GetValue(scope),
                Owner = (ulong)w.L.RecordOwner.GetValue(record), Actor = (ulong)w.L.RecordId.GetValue(record),
                Life = (uint)w.L.RecordLife.GetValue(record), Version = (uint)w.L.RecordVersion.GetValue(record) };
            if (!MtActorPose((byte[])w.L.RecordPayload.GetValue(record), key.Owner, out key.Stream, out key.TimestampBits))
            { w.ParserErrors++; return default; }
            return key;
        }
        // Bounded, allocation-free metadata parser for the exact WorldActorState layout. No pooled reader,
        // deserializer, UTF8 strings, packet dumps, private return proofs or transport incarnation headers.
        private static bool MtActorPose(byte[] data, ulong owner, out uint stream, out uint time)
        {
            stream = time = 0;
            try
            {
                if (data == null || data.Length > 16384) return false;
                int p = 5; MtSkipString(data, ref p); p += 12; MtSkipString(data, ref p); p += 17;
                if (p >= data.Length) return false;
                int slots = data[p++]; if (slots > 64) return false;
                for (int i = 0; i < slots; i++) { p += 4; MtSkipString(data, ref p); p += 4; }
                p += 9; int length = BitConverter.ToInt32(data, p); p += 4;
                if (length < 64 || length != data.Length - p || BitConverter.ToUInt64(data, p) != owner) return false;
                stream = BitConverter.ToUInt32(data, p + 8); int q = p + 13;
                if ((data[p + 12] & ~1) != 0) return false;
                if ((data[p + 12] & 1) != 0) MtSkipString(data, ref q);
                if (q + 51 != data.Length) return false;
                time = BitConverter.ToUInt32(data, q + 47); return true;
            }
            catch (ArgumentException) { return false; }
            catch (IndexOutOfRangeException) { return false; }
            catch (InvalidDataException) { return false; }
        }
        private static void MtSkipString(byte[] data, ref int p)
        {
            uint n = 0; int shift = 0;
            while (true)
            {
                if (p < 0 || p >= data.Length || shift >= 35) throw new InvalidDataException();
                byte b = data[p++]; if (shift == 28 && b > 7) throw new InvalidDataException();
                n |= (uint)(b & 127) << shift; if ((b & 128) == 0) break; shift += 7;
            }
            if (n > data.Length - p) throw new InvalidDataException(); p += (int)n;
        }
        private static MtKey MtBufferKey(MtWindow w, object buffer)
        {
            foreach (DictionaryEntry pair in (IDictionary)w.L.Peers.GetValue(w.Remotes))
            {
                if (!ReferenceEquals(w.L.PeerBuffer.GetValue(pair.Value), buffer)) continue;
                ulong owner = (ulong)pair.Key;
                uint life = (uint)w.L.PeerLife.GetValue(pair.Value);
                for (int i = 0; i < w.ActorKeys.Length; i++)
                    if (w.ActorKeys[i].Owner == owner && w.ActorKeys[i].Life == life) return w.ActorKeys[i];
                return new MtKey { Session = w.ScopeSession, Match = w.ScopeMatch, Owner = owner,
                    Life = life, Stream = (uint)w.L.PeerStream.GetValue(pair.Value) };
            }
            w.UnmappedBuffers++; return default;
        }
        private static void MtRememberActor(MtWindow w, MtKey key)
        {
            if (!w.Select(key)) return;
            for (int i = 0; i < w.ActorKeys.Length; i++)
                if (w.ActorKeys[i].Owner == key.Owner || w.ActorKeys[i].Owner == 0) { w.ActorKeys[i] = key; return; }
            w.ActorOverflow++;
        }
        private static void MtSnapshot(MtWindow w, bool after)
        {
            foreach (DictionaryEntry pair in (IDictionary)w.L.WorldObjects.GetValue(w.World))
            {
                var key = MtRecord(w, pair.Value); MtRememberActor(w, key); MtBoundaryPut(w, after, 0, 0, key);
            }
            foreach (DictionaryEntry pair in (IDictionary)w.L.Pending.GetValue(w.Channel))
                foreach (DictionaryEntry state in (IDictionary)w.L.PendingStates.GetValue(pair.Value))
                    MtBoundaryPut(w, after, 1, (ulong)pair.Key, MtRecord(w, state.Value));
            foreach (DictionaryEntry pair in (IDictionary)w.L.Views.GetValue(w.Native))
            {
                var view = pair.Value; var app = w.L.ViewApplication.GetValue(view);
                MtBoundaryPut(w, after, 2, 0, MtRecord(w, w.L.ViewRecord.GetValue(view)), (uint)w.L.ViewApplied.GetValue(view),
                    (bool)w.L.AppPending.GetValue(app), (bool)w.L.AppDeferred.GetValue(app));
            }
            foreach (DictionaryEntry pair in (IDictionary)w.L.Peers.GetValue(w.Remotes))
            {
                var buffer = (InterpolationBuffer)w.L.PeerBuffer.GetValue(pair.Value);
                if (buffer == null || buffer.Count == 0) continue;
                var key = MtBufferKey(w, buffer); var samples = (InterpolationSample[])w.L.BufferArray.GetValue(buffer);
                int head = (int)w.L.BufferHead.GetValue(buffer);
                key.Stream = (uint)w.L.PeerStream.GetValue(pair.Value); key.Version = 0; // actual inserted version is not retained by buffer
                for (int i = 0; i < buffer.Count; i++)
                {
                    key.TimestampBits = MtBits(samples[(head - buffer.Count + i + samples.Length) % samples.Length].RemoteTimestamp);
                    MtBoundaryPut(w, after, 3, (ulong)pair.Key, key);
                }
            }
        }
        private static void MtBoundaryPut(MtWindow w, bool after, int kind, ulong peer, MtKey key, uint applied = 0, bool pending = false, bool deferred = false)
        {
            if (!w.Select(key)) return;
            int i = after ? w.AfterCount : w.BeforeCount;
            if (i == MtBoundaryCapacity) { w.BoundaryOverflow++; return; }
            (after ? w.After : w.Before)[i] = new MtBoundary { Kind = kind, Peer = peer, Key = key, AppliedVersion = applied, Pending = pending, Deferred = deferred };
            if (after) w.AfterCount++; else w.BeforeCount++;
        }
        private static void MtCancellation(MtWindow w, ulong actor, ulong recipient)
        {
            foreach (DictionaryEntry pair in (IDictionary)w.L.Pending.GetValue(w.Channel))
            {
                if (recipient != 0 && (ulong)pair.Key != recipient) continue;
                foreach (DictionaryEntry state in (IDictionary)w.L.PendingStates.GetValue(pair.Value))
                {
                    if (actor != 0 && (ulong)state.Key != actor) continue;
                    var key = MtRecord(w, state.Value); if (w.Select(key)) MtEmit(w, MtStage.CancelQueue, key, peer: (ulong)pair.Key);
                }
            }
            if (actor != 0)
            {
                var key = MtRecord(w, MtFieldAt(w.L.Views, w.Native, actor, w.L.ViewRecord));
                if (w.Select(key)) MtEmit(w, MtStage.CancelView, key);
            }
        }
        private static MtPose MtPoseOf(AircraftStatePacket p, long tick, int index) => new MtPose { Tick = tick, EventIndex = index,
            X = p.PosX, Y = p.PosY, Z = p.PosZ, Qx = p.RotX, Qy = p.RotY, Qz = p.RotZ, Qw = p.RotW, Vx = p.VelX, Vy = p.VelY, Vz = p.VelZ };
        private static MtPose MtPoseOf(InterpolationSample p, long tick) => new MtPose { Tick = tick, EventIndex = -1,
            X = p.PosX, Y = p.PosY, Z = p.PosZ, Qx = p.RotX, Qy = p.RotY, Qz = p.RotZ, Qw = p.RotW, Vx = p.VelX, Vy = p.VelY, Vz = p.VelZ };
        private static bool MtBeginPresentation(MtWindow w, object controller, float time, out int index)
        {
            index = -1; int slot = -1;
            for (int i = 0; i < w.Controllers.Length; i++)
            {
                if (ReferenceEquals(w.Controllers[i], controller)) { slot = i; break; }
                if (w.Controllers[i] == null) { w.Controllers[i] = controller; slot = i; break; }
            }
            if (slot < 0) { w.PresentationOverflow++; return false; }
            long now = Stopwatch.GetTimestamp(); if (now < w.NextPresentation[slot]) return false;
            w.NextPresentation[slot] = now + Stopwatch.Frequency / 10;
            var buffer = w.L.ControllerBuffer.GetValue(controller); if (buffer == null) return false;
            var key = MtBufferKey(w, buffer); if (!w.Select(key)) return false;
            if (w.PresentationCount == w.Presentations.Length) { w.PresentationOverflow++; return false; }
            index = w.PresentationCount++; w.CurrentPresentation = index; w.PresentationBuffer = buffer;
            w.Presentations[index] = new MtPresentation { Tick = now, LatestCanonical = key, LocalTime = time,
                Frame = Time.frameCount, FixedOrdinal = w.FixedOrdinal, TimeScale = Time.timeScale };
            return true;
        }
        private static void MtEndPresentation(MtWindow w, object controller, int index, bool completed)
        {
            var entry = w.Presentations[index]; entry.Completed = completed;
            var body = w.L.ControllerBody.GetValue(controller) as Rigidbody;
            var origin = w.L.ControllerOrigin.GetValue(controller) as FloatingOriginService;
            if (body != null && origin != null)
            {
                // Pure coordinate helper reads the offset; it does not query/repair readiness or advance clocks.
                origin.GetCumulativeOffset(out entry.OriginX, out entry.OriginY, out entry.OriginZ);
                var p = body.position; var q = body.rotation; var v = body.velocity; entry.HasBody = true;
                entry.Body = new MtPose { Tick = Stopwatch.GetTimestamp(), EventIndex = -1,
                    X = p.x + entry.OriginX, Y = p.y + entry.OriginY, Z = p.z + entry.OriginZ,
                    Qx = q.x, Qy = q.y, Qz = q.z, Qw = q.w, Vx = v.x, Vy = v.y, Vz = v.z };
            }
            w.Presentations[index] = entry;
        }
        private static object MtReport(MtWindow w, JObject command, long entered)
        {
            int offset = (int?)command["offset"] ?? 0, limit = (int?)command["limit"] ?? 1024;
            if (offset < 0 || limit < 0 || limit > 4096) throw new ArgumentException("offset >= 0; limit 0..4096");
            string section = (string)command["section"] ?? "events";
            Array data; int total;
            switch (section)
            {
                case "events": total = w.Count; data = MtPage(w.Events, total, offset, limit); break;
                case "captures": total = w.CaptureCount; data = MtPage(w.Captures, total, offset, limit); break;
                case "presentation": total = w.PresentationCount; data = MtPage(w.Presentations, total, offset, limit); break;
                case "quality": total = w.Quality.Count; data = MtQualityPage(w.Quality, offset, limit); break;
                default: throw new ArgumentException("section must be events, captures, presentation or quality");
            }
            if (w.Summary == null) w.Summary = MtSummary(w);
            return new { schemaVersion = 1, productionSha256 = w.Hash, clockFrequency = Stopwatch.Frequency,
                commandEnterTicks = entered, commandExitTicks = Stopwatch.GetTimestamp(), startTicks = w.Start, stopTicks = w.Stop,
                startCommandEnterTicks = w.StartCommandEnter, stopCommandEnterTicks = w.StopCommandEnter,
                stopReason = w.StopReason, deadlineOvershootTicks = w.DeadlineOvershoot, summary = w.Summary,
                section, offset, total, nextOffset = offset + data.Length < total ? (int?)(offset + data.Length) : null, data,
                before = MtPage(w.Before, w.BeforeCount, 0, MtBoundaryCapacity), after = MtPage(w.After, w.AfterCount, 0, MtBoundaryCapacity),
                stages = Enum.GetNames(typeof(MtStage)), hooks = w.Coverage, unsupported = w.Unsupported,
                quality = MtQualityMetadata(w.Quality),
                interpolationDuty = new { installed = w.InterpolationDutyInstalled, calls = w.InterpolationCalls,
                    modes = Enum.GetNames(typeof(InterpolationMode)), counts = w.InterpolationModes,
                    originalExceptions = w.InterpolationExceptions, observerErrors = w.InterpolationErrors,
                    foreignThreadCalls = w.InterpolationForeignThreads, observerSelfTicks = w.InterpolationSelfTicks,
                    complete = w.InterpolationDutyInstalled && w.InterpolationCalls > 0 && w.InterpolationExceptions == 0
                        && w.InterpolationErrors == 0 && w.InterpolationForeignThreads == 0,
                    boundary = "Every existing GetInterpolatedState return in this process while this trace runs, regardless of warning or 10Hz pose sampling; aggregate remote-buffer calls, not rendered FPS or between-correction physics." },
                keyRules = "Exact record: all key fields. Distinct pose: omit Version only. Capture/Submit require separate correlation; zero actor/stream/version are unknown. Same pose replacement is not a lost sample.",
                outcomes = "Queue/View/Accept/Apply:1 success,0 false,-1 original exception. Interpolation:1 inserted,2 old,3 invalid,0 unexplained,-1 exception. AdapterExit Aux=AddSample attempts. AdapterInner Aux bits=hasSequence,hasTime,hasStream,waiting. Queue/Send Aux=1 reliable.",
                clockRules = "Ticks are process-local Stopwatch ticks. Use command brackets/frequency; do not subtract host/client ticks. Cross-process matching uses exact scoped keys. RenderTime is authoritative for presentation source time; returned RemoteTimestamp can label an endpoint."
            };
        }
        private static T[] MtPage<T>(T[] array, int count, int offset, int limit)
        { int length = Math.Min(limit, Math.Max(0, count - offset)); var page = new T[length]; if (length != 0) Array.Copy(array, offset, page, 0, length); return page; }

        private static Exception MtInterpolationDuty(InterpolationBuffer __instance, Exception __exception)
        {
            var w = _mtActive;
            if (w == null || !w.Running || !w.PresentationEnabled) return __exception;
            if (Thread.CurrentThread.ManagedThreadId != w.Thread) { w.InterpolationForeignThreads++; return __exception; }
            long entered = Stopwatch.GetTimestamp();
            try
            {
                w.InterpolationCalls++;
                if (__exception != null) w.InterpolationExceptions++;
                else
                {
                    int mode = (int)__instance.LastMode;
                    if (mode < 0 || mode >= w.InterpolationModes.Length) w.InterpolationErrors++;
                    else w.InterpolationModes[mode]++;
                }
            }
            catch { w.InterpolationErrors++; }
            finally { w.InterpolationSelfTicks += Stopwatch.GetTimestamp() - entered; }
            return __exception;
        }

        // Optional quality extension. Its binding, errors, hooks and storage never affect core movement validity.
        // Rows begin ONLY when an original getter is called inside the original adaptive-policy method.
        private const int MtQualityCapacity = 64, MtPendingLimit = 256, MtPendingPeerLimit = 64;
        private struct MtQualityRow
        {
            public long PolicyEnterTicks, InputReadTicks, NetworkReturnTicks, ReliabilityReturnTicks, PolicyExitTicks;
            public int PolicyCall, Frame, FixedOrdinal, NetworkReturns, ReliabilityReturns;
            public float Time, FixedTime, TimeScale, AdaptiveBefore, AdaptiveAfter, ConfiguredHz, ConfiguredHzAfter, NextQualityTimeAtRead;
            public bool LowBandwidth, LowBandwidthAfter, HasCounterBaseline, HasConfigurationBracket, Completed;
            public bool NetworkReturned, ReliabilityReturned, NetworkThrew, ReliabilityThrew, PolicyThrew;
            public bool HasData;
            public float SmoothedRttMs, LastRttMs, SecondsSinceLastReceive;
            public uint SmoothedRttBits, LastRttBits, SecondsSinceReceiveBits;
            public int ConnectedPeerCount, PendingCount;
            public long ReliableSent, ReliableAcked, ReliableRetransmitted, ReliableDropped;
            public long PreviousRetransmits, PreviousDrops, RetransmitDelta, DropDelta;
            public bool PendingSnapshotRead, PendingScanTruncated, PendingCountMatches, PendingTimersValid;
            public int PendingObserved, PendingPeerMaps, UnknownPacketTypes, FragmentFrames, MalformedFrames;
            public int PendingZeroTimer, PendingRetryZero, PendingMaxRetries;
            public long PendingRetrySum;
            public float SinceLatestAttemptMinSeconds, SinceLatestAttemptMaxSeconds;
            public double SinceLatestAttemptSumSeconds;
        }
        private struct MtPendingDescriptor
        {
            internal int Group, Type, FragmentIndex;
            internal uint Transfer; // private, transient fragment grouping; never included in report
            internal bool Fragment, Malformed;
        }
        private sealed class MtQualityWindow
        {
            internal readonly MtQualityRow[] Rows = new MtQualityRow[MtQualityCapacity];
            internal readonly int[] DirectTypes = new int[MtQualityCapacity * 257], FragmentTypes = new int[MtQualityCapacity * 257];
            internal readonly MtPendingDescriptor[] Scratch = new MtPendingDescriptor[MtPendingLimit];
            internal readonly List<string> Hooks = new List<string>(), Limitations = new List<string>();
            internal FieldInfo LastRetries, LastDrops, NextQualityTime, ConnectionReliability, PendingMap, PacketData, PacketTimer, PacketRetries;
            internal MethodInfo NetworkMethod, ReliabilityMethod;
            internal int Count, Overflow, MissingHooks, InputErrors, PendingErrors, OriginalExceptions, ForeignThread;
            internal int PolicyCalls, NextCall, ActiveCall, ActiveRow = -1, PolicyDepth, FrozenPolicyDepth;
            internal int InputIncompleteRows, PendingIncompleteRows, UnknownTypeRows;
            internal long ActivePolicyEnter, SelfTicks;
            internal bool InputLayout, PendingLayout;
        }
        private struct MtQualityPolicyCall
        {
            internal MtWindow W;
            internal int PreviousCall, PreviousRow;
            internal long PreviousEnter;
        }
        private struct MtQualityGetterCall { internal MtWindow W; internal int Row; }

        private void MtInstallQuality(MtWindow w)
        {
            var q = w.Quality;
            MtBindQuality(q);
            MtQualityPatch(q, typeof(PluginRunner), "UpdateAdaptiveNetworkQuality", typeof(void),
                nameof(MtQualityPolicyPrefix), nameof(MtQualityPolicyFinalizer));
            q.NetworkMethod = MtQualityPatch(q, typeof(ConnectionManager), "GetNetworkQuality", typeof(NetworkQualitySnapshot),
                nameof(MtQualityGetterPrefix), nameof(MtQualityNetworkFinalizer));
            q.ReliabilityMethod = MtQualityPatch(q, typeof(ConnectionManager), "GetReliabilityStats", typeof(ReliabilityLayer.ReliabilityStats),
                nameof(MtQualityGetterPrefix), nameof(MtQualityReliabilityFinalizer));
            q.Limitations.Add("Quality rows observe original ConnectionManager getter returns only inside UpdateAdaptiveNetworkQuality; no getter or clock provider is invoked by this observer. Owner filtering does not filter aggregate policy inputs.");
            q.Limitations.Add("Configured/low-bandwidth values bracket the original policy evaluation; they are passive config reads, not intercepted policy locals. Changed brackets make policyInputsComplete false.");
            q.Limitations.Add("Pending TimeSinceSend is ConnectionManager.Update deltaTime seconds (PluginRunner supplies unscaledDeltaTime), reset to zero on retransmit; it is not total residence age or a Stopwatch timestamp. Total age is unsupported.");
            q.Limitations.Add("Pending snapshot is immediately after the existing GetReliabilityStats return, bounded to 256 packets/64 peer maps. Types are application packet bytes; sibling fragments are classified only when fragment index zero remains in that same pending peer map. Unknown types remain explicit; no payload, endpoint, sequence, transfer ID, wire identity or private token is reported.");
            q.Limitations.Add("Quality self time excludes Harmony dispatch/boxing/JIT/GC externalities. This is observation of policy inputs/results, not proof that inventory timing caused a rate choice.");
        }
        private static void MtBindQuality(MtQualityWindow q)
        {
            try
            {
                q.LastRetries = MtLayout.F(typeof(PluginRunner), "_lastReliableRetransmits");
                q.LastDrops = MtLayout.F(typeof(PluginRunner), "_lastReliableDrops");
                q.NextQualityTime = MtLayout.F(typeof(PluginRunner), "_nextNetworkQualityUpdateTime"); q.InputLayout = true;
            }
            catch { q.InputErrors++; q.Limitations.Add("Policy counter/timer field layout unavailable; delta baseline unsupported."); }
            try
            {
                q.ConnectionReliability = MtLayout.F(typeof(ConnectionManager), "_reliability");
                q.PendingMap = MtLayout.F(typeof(ReliabilityLayer), "_pendingByPeer");
                var packet = typeof(ReliabilityLayer).GetNestedType("PendingPacket", BindingFlags.NonPublic);
                q.PacketData = MtLayout.F(packet, "FramedData"); q.PacketTimer = MtLayout.F(packet, "TimeSinceSend");
                q.PacketRetries = MtLayout.F(packet, "RetryCount"); q.PendingLayout = true;
            }
            catch { q.PendingErrors++; q.Limitations.Add("Pending reliability field layout unavailable; pending timers/type counts unsupported."); }
        }
        private MethodInfo MtQualityPatch(MtQualityWindow q, Type type, string name, Type result, string prefix, string finalizer)
        {
            try
            {
                var method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (method == null || method.ReturnType != result) throw new MissingMethodException();
                _mtHarmony.Patch(method, prefix: new HarmonyMethod(typeof(RuntimeProbe), prefix), finalizer: new HarmonyMethod(typeof(RuntimeProbe), finalizer));
                q.Hooks.Add(type.Name + "." + name + "() -> " + result.Name); return method;
            }
            catch { q.MissingHooks++; q.Limitations.Add(type.Name + "." + name + ": optional exact signature/patch unavailable"); return null; }
        }
        private static void MtQualityPolicyPrefix(object __instance, out MtQualityPolicyCall __state)
        {
            __state = default; var w = _mtActive;
            if (w == null || !ReferenceEquals(__instance, w.Runner)) return;
            var q = w.Quality;
            if (Thread.CurrentThread.ManagedThreadId != w.Thread) { Interlocked.Increment(ref q.ForeignThread); return; }
            long entered = Stopwatch.GetTimestamp();
            try
            {
                __state = new MtQualityPolicyCall { W = w, PreviousCall = q.ActiveCall, PreviousRow = q.ActiveRow, PreviousEnter = q.ActivePolicyEnter };
                q.PolicyCalls++; q.PolicyDepth++; q.ActiveCall = ++q.NextCall; q.ActiveRow = -1; q.ActivePolicyEnter = entered;
            }
            catch { q.InputErrors++; }
            finally { q.SelfTicks += Stopwatch.GetTimestamp() - entered; }
        }
        private static Exception MtQualityPolicyFinalizer(Exception __exception, MtQualityPolicyCall __state)
        {
            var w = __state.W; if (w == null || !w.Running) return __exception;
            var q = w.Quality; long entered = Stopwatch.GetTimestamp();
            try
            {
                if (q.ActiveRow >= 0)
                {
                    var r = q.Rows[q.ActiveRow]; r.PolicyExitTicks = entered; r.PolicyThrew = __exception != null;
                    r.AdaptiveAfter = (float)w.L.Adaptive.GetValue(w.Runner);
                    r.ConfiguredHzAfter = ModConfig.StateSendRateHz?.Value ?? 60; r.LowBandwidthAfter = ModConfig.LowBandwidthMode?.Value ?? false;
                    r.Completed = __exception == null; q.Rows[q.ActiveRow] = r;
                    if (!MtQualityInputsValid(r)) q.InputIncompleteRows++;
                    if (!r.PendingSnapshotRead || !r.PendingCountMatches || r.PendingScanTruncated || !r.PendingTimersValid) q.PendingIncompleteRows++;
                    if (r.UnknownPacketTypes != 0 || r.MalformedFrames != 0) q.UnknownTypeRows++;
                }
                if (__exception != null) q.OriginalExceptions++;
            }
            catch { q.InputErrors++; }
            finally
            {
                q.PolicyDepth--; q.ActiveCall = __state.PreviousCall; q.ActiveRow = __state.PreviousRow; q.ActivePolicyEnter = __state.PreviousEnter;
                q.SelfTicks += Stopwatch.GetTimestamp() - entered;
            }
            return __exception;
        }
        private static int MtReserveQualityRow(MtQualityWindow q)
        {
            if (q.Count == q.Rows.Length) { q.Overflow++; return -2; }
            return q.Count++;
        }
        private static void MtQualityGetterPrefix(object __instance, out MtQualityGetterCall __state)
        {
            __state = default; var w = _mtActive;
            if (w == null || !ReferenceEquals(__instance, w.Connection)) return;
            var q = w.Quality;
            if (Thread.CurrentThread.ManagedThreadId != w.Thread) { Interlocked.Increment(ref q.ForeignThread); return; }
            if (q.PolicyDepth == 0) return; // Other callers, including diagnostics, are not policy samples.
            long entered = Stopwatch.GetTimestamp();
            try
            {
                if (q.ActiveRow == -1)
                {
                    q.ActiveRow = MtReserveQualityRow(q);
                    if (q.ActiveRow >= 0)
                    {
                        // Retain the row/state even if an optional field read fails below.
                        __state = new MtQualityGetterCall { W = w, Row = q.ActiveRow };
                        MtReadQualityInputs(w, q.ActiveRow, entered);
                    }
                }
                if (q.ActiveRow >= 0) __state = new MtQualityGetterCall { W = w, Row = q.ActiveRow };
            }
            catch { q.InputErrors++; }
            finally { q.SelfTicks += Stopwatch.GetTimestamp() - entered; }
        }
        // Separate the native clock boundary from the pure call-scope/accounting path.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void MtReadQualityInputs(MtWindow w, int row, long entered)
        {
            var q = w.Quality;
            var r = new MtQualityRow { PolicyCall = q.ActiveCall, PolicyEnterTicks = q.ActivePolicyEnter,
                InputReadTicks = entered, Frame = Time.frameCount, FixedOrdinal = w.FixedOrdinal,
                Time = Time.time, FixedTime = Time.fixedTime, TimeScale = Time.timeScale,
                AdaptiveBefore = (float)w.L.Adaptive.GetValue(w.Runner),
                ConfiguredHz = ModConfig.StateSendRateHz?.Value ?? 60, LowBandwidth = ModConfig.LowBandwidthMode?.Value ?? false,
                HasConfigurationBracket = true };
            q.Rows[row] = r;
            if (q.InputLayout)
            {
                r.PreviousRetransmits = (long)q.LastRetries.GetValue(w.Runner); r.PreviousDrops = (long)q.LastDrops.GetValue(w.Runner);
                r.NextQualityTimeAtRead = (float)q.NextQualityTime.GetValue(w.Runner); r.HasCounterBaseline = true;
                q.Rows[row] = r;
            }
        }
        private static void MtStoreNetwork(ref MtQualityRow r, NetworkQualitySnapshot value, long tick)
        {
            r.NetworkReturned = true; r.NetworkReturns++; r.NetworkReturnTicks = tick;
            r.HasData = value.HasData; r.ConnectedPeerCount = value.ConnectedPeerCount;
            r.SmoothedRttMs = value.SmoothedRttMs; r.LastRttMs = value.LastRttMs; r.SecondsSinceLastReceive = value.SecondsSinceLastReceive;
            r.SmoothedRttBits = MtBits(value.SmoothedRttMs); r.LastRttBits = MtBits(value.LastRttMs); r.SecondsSinceReceiveBits = MtBits(value.SecondsSinceLastReceive);
        }
        private static void MtStoreReliability(ref MtQualityRow r, ReliabilityLayer.ReliabilityStats value, long tick)
        {
            r.ReliabilityReturned = true; r.ReliabilityReturns++; r.ReliabilityReturnTicks = tick;
            r.PendingCount = value.PendingCount; r.ReliableSent = value.ReliableSent; r.ReliableAcked = value.ReliableAcked;
            r.ReliableRetransmitted = value.ReliableRetransmitted; r.ReliableDropped = value.ReliableDropped;
            if (r.HasCounterBaseline)
            {
                r.RetransmitDelta = Math.Max(0L, unchecked(value.ReliableRetransmitted - r.PreviousRetransmits));
                r.DropDelta = Math.Max(0L, unchecked(value.ReliableDropped - r.PreviousDrops));
            }
        }
        private static Exception MtQualityNetworkFinalizer(NetworkQualitySnapshot __result, Exception __exception, MtQualityGetterCall __state)
        {
            var w = __state.W; if (w == null || !w.Running) return __exception;
            var q = w.Quality; long entered = Stopwatch.GetTimestamp();
            try
            {
                if (__exception == null) MtStoreNetwork(ref q.Rows[__state.Row], __result, entered);
                else { q.Rows[__state.Row].NetworkThrew = true; q.OriginalExceptions++; }
            }
            catch { q.InputErrors++; }
            finally { q.SelfTicks += Stopwatch.GetTimestamp() - entered; }
            return __exception;
        }
        private static Exception MtQualityReliabilityFinalizer(ReliabilityLayer.ReliabilityStats __result, Exception __exception, MtQualityGetterCall __state)
        {
            var w = __state.W; if (w == null || !w.Running) return __exception;
            var q = w.Quality; long entered = Stopwatch.GetTimestamp();
            try
            {
                if (__exception == null)
                {
                    MtStoreReliability(ref q.Rows[__state.Row], __result, entered);
                    if (q.PendingLayout)
                    {
                        try
                        {
                            var reliability = q.ConnectionReliability.GetValue(w.Connection);
                            if (reliability == null) q.PendingErrors++;
                            else MtReadPending(q, (IDictionary)q.PendingMap.GetValue(reliability), __state.Row);
                        }
                        catch { q.PendingErrors++; }
                    }
                }
                else { q.Rows[__state.Row].ReliabilityThrew = true; q.OriginalExceptions++; }
            }
            catch { q.InputErrors++; }
            finally { q.SelfTicks += Stopwatch.GetTimestamp() - entered; }
            return __exception;
        }
        private static MtPendingDescriptor MtDescribePending(byte[] data, int group)
        {
            var d = new MtPendingDescriptor { Group = group, Type = 256 };
            if (data == null || data.Length < 6 || data[0] != 0xfe) { d.Malformed = true; return d; }
            if (data[5] != 0xfd) { d.Type = data[5]; return d; }
            d.Fragment = true;
            if (data.Length < 23) { d.Malformed = true; return d; }
            d.Transfer = BitConverter.ToUInt32(data, 6); d.FragmentIndex = BitConverter.ToInt32(data, 10);
            int count = BitConverter.ToInt32(data, 14), bytes = BitConverter.ToInt32(data, 18);
            if (d.FragmentIndex < 0 || count <= 0 || d.FragmentIndex >= count || bytes <= 0) { d.Malformed = true; return d; }
            if (d.FragmentIndex == 0) d.Type = data[22];
            return d;
        }
        private static void MtReadPending(MtQualityWindow q, IDictionary maps, int row)
        {
            var r = q.Rows[row]; int count = 0, groups = 0;
            // Preserve the returned policy inputs, but replace rather than accumulate a repeated census.
            // Multiple getter returns still make the policy input row explicitly incomplete.
            Array.Clear(q.DirectTypes, row * 257, 257); Array.Clear(q.FragmentTypes, row * 257, 257);
            r.PendingSnapshotRead = r.PendingScanTruncated = r.PendingCountMatches = false;
            r.PendingObserved = r.PendingPeerMaps = r.UnknownPacketTypes = r.FragmentFrames = r.MalformedFrames = 0;
            r.PendingZeroTimer = r.PendingRetryZero = r.PendingMaxRetries = 0; r.PendingRetrySum = 0;
            r.SinceLatestAttemptMinSeconds = r.SinceLatestAttemptMaxSeconds = 0; r.SinceLatestAttemptSumSeconds = 0;
            r.PendingTimersValid = true;
            try
            {
                foreach (DictionaryEntry peer in maps)
                {
                    if (groups == MtPendingPeerLimit) { r.PendingScanTruncated = true; break; }
                    groups++;
                    foreach (DictionaryEntry entry in (IDictionary)peer.Value)
                    {
                        if (count == MtPendingLimit) { r.PendingScanTruncated = true; break; }
                        var packet = entry.Value;
                        float age = (float)q.PacketTimer.GetValue(packet); int retries = (int)q.PacketRetries.GetValue(packet);
                        q.Scratch[count] = MtDescribePending((byte[])q.PacketData.GetValue(packet), groups);
                        if (float.IsNaN(age) || float.IsInfinity(age) || age < 0 || retries < 0) r.PendingTimersValid = false;
                        if (count == 0) r.SinceLatestAttemptMinSeconds = r.SinceLatestAttemptMaxSeconds = age;
                        else { r.SinceLatestAttemptMinSeconds = Math.Min(r.SinceLatestAttemptMinSeconds, age); r.SinceLatestAttemptMaxSeconds = Math.Max(r.SinceLatestAttemptMaxSeconds, age); }
                        r.SinceLatestAttemptSumSeconds += age; r.PendingRetrySum += retries;
                        r.PendingMaxRetries = Math.Max(r.PendingMaxRetries, retries);
                        if (age == 0) r.PendingZeroTimer++; if (retries == 0) r.PendingRetryZero++; count++;
                    }
                    if (r.PendingScanTruncated) break;
                }
                for (int i = 0; i < count; i++)
                {
                    var d = q.Scratch[i]; int type = d.Type;
                    if (d.Fragment && !d.Malformed && type == 256)
                    {
                        for (int j = 0; j < count; j++)
                        {
                            var first = q.Scratch[j];
                            if (first.Fragment && !first.Malformed && first.FragmentIndex == 0 && first.Group == d.Group && first.Transfer == d.Transfer)
                            { type = first.Type; break; }
                        }
                    }
                    if (d.Fragment) { r.FragmentFrames++; q.FragmentTypes[row * 257 + type]++; }
                    else q.DirectTypes[row * 257 + type]++;
                    if (type == 256) r.UnknownPacketTypes++; if (d.Malformed) r.MalformedFrames++;
                }
                r.PendingObserved = count; r.PendingPeerMaps = groups; r.PendingSnapshotRead = true;
                r.PendingCountMatches = count == r.PendingCount && !r.PendingScanTruncated;
                q.Rows[row] = r;
            }
            finally { Array.Clear(q.Scratch, 0, q.Scratch.Length); }
        }
        private static bool MtQualityInputsValid(MtQualityRow r) => r.Completed && !r.PolicyThrew && !r.NetworkThrew && !r.ReliabilityThrew
            && r.NetworkReturned && r.ReliabilityReturned && r.NetworkReturns == 1 && r.ReliabilityReturns == 1 && r.HasCounterBaseline
            && r.HasConfigurationBracket && MtBits(r.ConfiguredHz) == MtBits(r.ConfiguredHzAfter) && r.LowBandwidth == r.LowBandwidthAfter;
        private static object MtQualityMetadata(MtQualityWindow q)
        {
            bool inputs = q.Hooks.Count == 3 && q.MissingHooks == 0 && q.InputLayout && q.Count > 0 && q.Overflow == 0
                && q.InputErrors == 0 && q.InputIncompleteRows == 0 && q.OriginalExceptions == 0 && q.ForeignThread == 0 && q.FrozenPolicyDepth == 0 && q.PolicyDepth == 0;
            bool timers = q.PendingLayout && q.Count > 0 && q.PendingErrors == 0 && q.PendingIncompleteRows == 0 && q.Overflow == 0 && q.PolicyDepth == 0;
            bool types = timers && q.UnknownTypeRows == 0;
            return new { schemaVersion = 1, count = q.Count, capacity = MtQualityCapacity, policyCalls = q.PolicyCalls,
                qualityComplete = inputs && timers && types, policyInputsComplete = inputs, pendingTimersComplete = timers, pendingPacketTypesComplete = types,
                qualityErrors = q.InputErrors + q.PendingErrors + q.MissingHooks, inputErrors = q.InputErrors, pendingErrors = q.PendingErrors,
                overflow = q.Overflow, missingHooks = q.MissingHooks, originalExceptionObservations = q.OriginalExceptions,
                foreignThreadCalls = q.ForeignThread, frozenPolicyDepth = q.FrozenPolicyDepth, observerSelfTicks = q.SelfTicks,
                inputLayoutAvailable = q.InputLayout, pendingLayoutAvailable = q.PendingLayout, hooks = q.Hooks, limitations = q.Limitations };
        }
        private static object[] MtQualityPage(MtQualityWindow q, int offset, int limit)
        {
            var rows = MtPage(q.Rows, q.Count, offset, limit); var result = new object[rows.Length];
            for (int i = 0; i < rows.Length; i++)
            {
                var types = new List<object>(); int row = offset + i;
                for (int type = 0; type < 257; type++)
                {
                    int direct = q.DirectTypes[row * 257 + type], fragments = q.FragmentTypes[row * 257 + type];
                    if (direct + fragments == 0) continue;
                    types.Add(new { packetType = type == 256 ? (int?)null : type,
                        name = type == 256 ? "unknown" : Enum.GetName(typeof(PacketType), (byte)type), direct, fragments });
                }
                result[i] = new { inputs = rows[i], policyInputsComplete = MtQualityInputsValid(rows[i]), pendingPacketTypes = types };
            }
            return result;
        }
        private static object MtSummary(MtWindow w)
        {
            var stages = new List<object>();
            foreach (MtStage stage in Enum.GetValues(typeof(MtStage)))
            {
                var records = new HashSet<MtKey>(); var poses = new HashSet<MtKey>();
                int count = 0, samePoseReplacements = 0, differentPoseReplacements = 0;
                for (int i = 0; i < w.Count; i++)
                {
                    var e = w.Events[i]; if (e.Stage != (int)stage) continue; count++;
                    if (e.Key.Owner != 0) { records.Add(e.Key); poses.Add(e.Key.Pose()); }
                    if (e.Old.Owner != 0 && (stage == MtStage.Queue || stage == MtStage.View) && e.Outcome == 1)
                    { if (e.Key.Pose().Equals(e.Old.Pose())) samePoseReplacements++; else differentPoseReplacements++; }
                }
                stages.Add(new { stage = stage.ToString(), count, observedIncludingOverflow = w.TotalEventsByStage[(int)stage],
                    distinctRecordKeys = records.Count, distinctPoseKeys = poses.Count,
                    samePoseReplacements, differentPoseReplacements });
            }
            return new { stages, eventCount = w.Count, captureCount = w.CaptureCount, presentationCount = w.PresentationCount,
                overflow = w.Overflow, boundaryOverflow = w.BoundaryOverflow, captureOverflow = w.CaptureOverflow,
                presentationOverflow = w.PresentationOverflow, observerErrors = w.Errors, parserErrors = w.ParserErrors,
                actorMapOverflow = w.ActorOverflow, missingHooks = w.MissingHooks,
                originalExceptions = w.OriginalExceptions, foreignThreadCalls = w.ForeignThread, unmappedBuffers = w.UnmappedBuffers,
                observerSelfTicks = w.SelfTicks, boundaryTicks = w.BoundaryTicks, frozenInFlight = w.FrozenInFlight,
                traceComplete = w.Overflow == 0 && w.BoundaryOverflow == 0 && w.Errors == 0 && w.ParserErrors == 0
                    && w.ForeignThread == 0 && w.FrozenInFlight == 0 && w.MissingHooks == 0 && w.ActorOverflow == 0,
                captureComplete = w.CaptureOverflow == 0 && w.Overflow == 0 && w.Errors == 0,
                presentationEnabled = w.PresentationEnabled,
                presentationComplete = w.PresentationEnabled && w.PresentationOverflow == 0 && w.UnmappedBuffers == 0 && w.Errors == 0,
                warning = "Counts include attempts/rejections; filter outcomes and peer for accounting. Different-pose replacement is an opportunity, not proven loss: check all later Encode/Interpolation keys, cancellations, and both pending boundaries. Unexplained differences remain open."
            };
        }
    }
}
