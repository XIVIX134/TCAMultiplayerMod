#if NATIVE_AIRCRAFT_CLEANUP_OWNERSHIP_FIXTURE || NATIVE_AIRCRAFT_CLEANUP_OWNERSHIP_NATIVE_CHECK
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using HarmonyLib;
using Mono.Cecil;
using TCAMultiplayer.Patches;

#if NATIVE_AIRCRAFT_CLEANUP_OWNERSHIP_FIXTURE
// Engine boundaries only. The actual production transpiler and the repository's
// real Harmony assembly are used, including patching these managed methods.
// These doubles model observable sensor state, not the native sensor algorithms.
namespace UnityEngine
{
    public class Object
    {
        public bool Destroyed;
        public static int EqualityCalls;
        public static bool operator ==(Object left, Object right)
        {
            EqualityCalls++;
            bool leftNull = ReferenceEquals(left, null), rightNull = ReferenceEquals(right, null);
            if (leftNull && rightNull) return true;
            if (leftNull) return right.Destroyed;
            if (rightNull) return left.Destroyed;
            return ReferenceEquals(left, right);
        }
        public static bool operator !=(Object left, Object right) => !(left == right);
        public override bool Equals(object other) => ReferenceEquals(this, other);
        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }
}
namespace Falcon.Targeting
{
    public class Target : UnityEngine.Object
    {
        public bool deferredDestroy;
    }
    public class Radar
    {
        public static readonly List<Radar> ActiveRadars = new List<Radar>();
        public static readonly Dictionary<Target, HashSet<Radar>> RadarLocked = new Dictionary<Target, HashSet<Radar>>();
        public static readonly Dictionary<Target, HashSet<Radar>> RadarTracking = new Dictionary<Target, HashSet<Radar>>();
        public Target OwnTarget { get; set; }
        public Target LockedTarget;
        public readonly HashSet<Target> DetectedTargets = new HashSet<Target>();
        public bool Active = true;
        public int Calls;
        public Exception Failure;
        public void SetActive(bool value)
        {
            Calls++;
            if (Failure != null) throw Failure;
            Active = value;
            if (value) { ActiveRadars.Add(this); return; }
            foreach (var target in DetectedTargets)
                if (RadarTracking.TryGetValue(target, out var tracking))
                { tracking.Remove(this); if (tracking.Count == 0) RadarTracking.Remove(target); }
            DetectedTargets.Clear();
            if (!ReferenceEquals(LockedTarget, null) && RadarLocked.TryGetValue(LockedTarget, out var locked))
            { locked.Remove(this); if (locked.Count == 0) RadarLocked.Remove(LockedTarget); }
            LockedTarget = null;
            ActiveRadars.Remove(this);
        }
    }
    public class ThreatWarning
    {
        public Radar OwnRadar;
        public readonly HashSet<Radar> Threats = new HashSet<Radar>();
        public readonly HashSet<object> Missiles = new HashSet<object>();
        public readonly List<Radar> PendingRadarRemovals = new List<Radar>();
        public readonly List<object> PendingMissileRemovals = new List<object>();
        public bool WasNewThreatDetectedLastRefresh;
        public bool Active = true;
        public int Calls;
        public Exception Failure;
        public void SetActive(bool value)
        {
            Calls++;
            if (Failure != null) throw Failure;
            Active = value;
            if (!value)
            {
                Threats.Clear(); PendingRadarRemovals.Clear(); PendingMissileRemovals.Clear();
                // The verified native Reset does not clear Missiles or this flag.
            }
        }
    }
}
namespace Falcon.UniversalAircraft
{
    public class UniAircraft : UnityEngine.Object
    {
        public Target Target = new Target();
        public Radar Radar { get; set; }
        public ThreatWarning ThreatWarning { get; set; }
        public int OriginUnsubscribed, PartsCleared, EffectsCleaned, RootDestroyed, PartsFinally, EffectsFinally;
        public bool SkipSensors, SkipRadar;
        public Exception PartsFailure, EffectsFailure;
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OnDestroy()
        {
            OriginUnsubscribed++;
            try { if (PartsFailure != null) throw PartsFailure; PartsCleared++; }
            finally { PartsFinally++; }
            if (SkipSensors) return;
            if (!SkipRadar) Radar.SetActive(false);
            ThreatWarning.SetActive(false);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FinalDestroyAircraft()
        {
            if (SkipSensors) return;
            if (!SkipRadar) Radar.SetActive(false);
            ThreatWarning.SetActive(false);
            try { if (EffectsFailure != null) throw EffectsFailure; EffectsCleaned++; }
            finally { EffectsFinally++; }
            RootDestroyed++;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Cleanup(bool final) { if (final) FinalDestroyAircraft(); else OnDestroy(); }
    }
}
#endif

public static class NativeAircraftCleanupOwnershipFixtureTests
{
    private static readonly MethodInfo Transpiler = typeof(NativeAircraftCleanupPatch).GetMethod("Transpiler", BindingFlags.NonPublic | BindingFlags.Static);
    private static readonly MethodInfo Destroy = AccessTools.DeclaredMethod(typeof(UniAircraft), "OnDestroy", Type.EmptyTypes);
    private static readonly MethodInfo FinalDestroy = AccessTools.DeclaredMethod(typeof(UniAircraft), "FinalDestroyAircraft", Type.EmptyTypes);
    private static int assertions;
    private static void Require(bool condition, string message)
    { assertions++; if (!condition) throw new InvalidOperationException(message); }

    private static List<CodeInstruction> Transform(List<CodeInstruction> code, MethodBase target)
    {
        try { return ((IEnumerable<CodeInstruction>)Transpiler.Invoke(null, new object[] { code, target })).ToList(); }
        catch (TargetInvocationException error) { throw error.InnerException; }
    }

    private static void ExactRewrite(MethodInfo method)
    { ExactRewrite(PatchProcessor.GetOriginalInstructions(method), method); }

    private static void ExactRewrite(List<CodeInstruction> before, MethodInfo method)
    {
        var opcodes = before.Select(c => c.opcode).ToArray();
        var operands = before.Select(c => c.operand).ToArray();
        var labels = before.Select(c => c.labels.ToArray()).ToArray();
        var blocks = before.Select(c => c.blocks.Select(b => Tuple.Create(b.blockType, b.catchType)).ToArray()).ToArray();
        var after = Transform(before, method);
        Require(after.Count == before.Count + 2, "Expected exactly two retiring-owner loads per cleanup method");
        int changed = 0;
        int output = 0;
        for (int i = 0; i < before.Count; i++)
        {
            Require(before[i].opcode == opcodes[i] && Equals(before[i].operand, operands[i]), "Input instruction mutated");
            Require(before[i].labels.SequenceEqual(labels[i])
                && before[i].blocks.Select(b => Tuple.Create(b.blockType, b.catchType)).SequenceEqual(blocks[i]), "Input metadata mutated");
            bool sensorCall = before[i].opcode == OpCodes.Callvirt && i >= 3 && before[i - 1].opcode == OpCodes.Ldc_I4_0
                && (Equals(before[i].operand, AccessTools.Method(typeof(Radar), nameof(Radar.SetActive), new[] { typeof(bool) }))
                    || Equals(before[i].operand, AccessTools.Method(typeof(ThreatWarning), nameof(ThreatWarning.SetActive), new[] { typeof(bool) })));
            if (sensorCall)
            {
                Require(after[output].opcode == OpCodes.Ldarg_0 && after[output].operand == null
                    && after[output].labels.Count == 0 && after[output].blocks.Count == 0, "Retiring owner was not loaded directly before a sensor call");
                output++;
            }
            var rewritten = after[output++];
            Require(labels[i].SequenceEqual(rewritten.labels)
                && blocks[i].SequenceEqual(rewritten.blocks.Select(b => Tuple.Create(b.blockType, b.catchType))), "Harmony control-flow metadata changed");
            if (before[i].opcode == rewritten.opcode && Equals(before[i].operand, rewritten.operand)) continue;
            changed++;
            Require(before[i].opcode == OpCodes.Callvirt && rewritten.opcode == OpCodes.Call, "Changed a non-call instruction");
            var oldCall = (MethodInfo)before[i].operand;
            var newCall = (MethodInfo)rewritten.operand;
            Require(oldCall.Name == "SetActive" && newCall.DeclaringType == typeof(NativeAircraftCleanupPatch), "Unexpected replacement");
            var expectedParameters = new[] { oldCall.DeclaringType, typeof(bool), typeof(UniAircraft) };
            Require(newCall.IsStatic && newCall.ReturnType == oldCall.ReturnType
                && newCall.GetParameters().Select(p => p.ParameterType).SequenceEqual(expectedParameters), "Unexpected wrapper stack contract");
        }
        Require(changed == 2, "Exactly two native disable calls must change");
        Require(output == after.Count, "Unexpected trailing instruction");
        Console.WriteLine("IL delta " + method.Name + ": " + before.Count + " -> " + after.Count
            + " instructions; exactly 2 calls changed; two retiring-owner loads; labels/blocks/other instructions retained");
    }

    private static bool Calls(Mono.Cecil.Cil.Instruction code, string owner, string method)
    { var member = code.Operand as MethodReference; return member != null && member.DeclaringType.FullName == owner && member.Name == method; }

    private static void NativeShape(string file)
    {
        using (var hash = SHA256.Create())
            Require(BitConverter.ToString(hash.ComputeHash(File.ReadAllBytes(file))).Replace("-", "") ==
                "5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B", "Wrong native reference hash");
        using (var assembly = AssemblyDefinition.ReadAssembly(file))
        {
            var module = assembly.MainModule;
            Require(module.Mvid.ToString() == "483b3962-4275-468c-8379-68682a482c9a", "Wrong native MVID");
            var aircraft = module.GetType("Falcon.UniversalAircraft.UniAircraft");
            var warning = module.GetType("Falcon.Targeting.ThreatWarning");
            var ownRadar = warning.Fields.Single(f => f.Name == "OwnRadar");
            Require(ownRadar.IsPublic && !ownRadar.IsStatic && ownRadar.FieldType.FullName == "Falcon.Targeting.Radar",
                "Warning OwnRadar is no longer the verified public managed field");
            var constructor = warning.Methods.Single(m => m.IsConstructor && !m.IsStatic);
            Require(constructor.Parameters.Count == 1 && constructor.Parameters[0].ParameterType.FullName == ownRadar.FieldType.FullName
                && constructor.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld && Equals(i.Operand, ownRadar)
                    && i.Previous.OpCode == Mono.Cecil.Cil.OpCodes.Ldarg_1), "Warning constructor no longer retains its supplied radar");
            var reset = warning.Methods.Single(m => m.Name == "Reset");
            Require(reset.Body.Instructions.Where(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ldfld)
                .Select(i => ((FieldReference)i.Operand).Name).SequenceEqual(new[] { "Threats", "toRemoveRadars", "toRemoveMissiles" }),
                "Warning reset state differs from the behavior scaffold");
            var deactivate = warning.Methods.Single(m => m.Name == "Deactivate");
            Require(deactivate.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld
                && ((FieldReference)i.Operand).Name == "IsActive" && i.Previous.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_0)
                && deactivate.Body.Instructions.Any(i => Calls(i, warning.FullName, "Reset")), "Warning deactivate no longer disables and resets");
            var targetField = aircraft.Fields.Single(f => f.Name == "Target");
            Require(targetField.IsPublic && !targetField.IsStatic && targetField.FieldType.FullName == "Falcon.Targeting.Target", "Retiring Target is no longer a direct managed field");
            var ownship = module.GetType("Falcon.Targeting.Radar").Methods.Single(m => m.Name == "get_OwnTarget");
            var ownshipCode = ownship.Body.Instructions;
            Require(!ownship.IsStatic && ownship.ReturnType.FullName == targetField.FieldType.FullName
                && ownshipCode.Count == 3 && ownshipCode[0].OpCode == Mono.Cecil.Cil.OpCodes.Ldarg_0
                && ownshipCode[1].OpCode == Mono.Cecil.Cil.OpCodes.Ldfld && ownshipCode[2].OpCode == Mono.Cecil.Cil.OpCodes.Ret
                && ((FieldReference)ownshipCode[1].Operand).Name == "<OwnTarget>k__BackingField", "OwnTarget no longer has the verified managed getter");
            foreach (string name in new[] { "Radar", "ThreatWarning" })
            {
                var sensor = module.GetType("Falcon.Targeting." + name);
                Require(sensor.BaseType.FullName == "System.Object", "Sensor now needs Unity liveness semantics");
                Require(!sensor.Methods.Any(m => m.Name == "op_Equality" || m.Name == "op_Inequality"), "Sensor null semantics changed");
                var setter = sensor.Methods.Single(m => m.Name == "SetActive");
                Require(!setter.IsStatic && !setter.IsVirtual && setter.ReturnType.FullName == "System.Void"
                    && setter.Parameters.Count == 1 && setter.Parameters[0].ParameterType.FullName == "System.Boolean", "SetActive signature changed");
                var getter = aircraft.Methods.Single(m => m.Name == "get_" + name);
                var body = getter.Body.Instructions;
                Require(!getter.IsStatic && getter.ReturnType.FullName == sensor.FullName && body.Count == 3
                    && body[0].OpCode == Mono.Cecil.Cil.OpCodes.Ldarg_0
                    && body[1].OpCode == Mono.Cecil.Cil.OpCodes.Ldfld
                    && body[2].OpCode == Mono.Cecil.Cil.OpCodes.Ret, "Sensor no longer has the verified field-only getter");
                Require(((FieldReference)body[1].Operand).Name == "<" + name + ">k__BackingField", "Different sensor field");
            }
            foreach (string name in new[] { "OnDestroy", "FinalDestroyAircraft" })
            {
                var method = aircraft.Methods.Single(m => m.Name == name);
                bool final = name == "FinalDestroyAircraft";
                Require(method.IsPrivate && !method.IsStatic && method.ReturnType.FullName == "System.Void" && method.Parameters.Count == 0, "Cleanup signature changed");
                Require(method.Body.CodeSize == (final ? 52 : 128), "Native cleanup IL size changed");
                Require(method.Body.ExceptionHandlers.Count == (final ? 0 : 1), "Native cleanup exception structure changed");
                var code = method.Body.Instructions;
                foreach (string sensor in new[] { "Radar", "ThreatWarning" })
                {
                    var call = code.Single(i => Calls(i, "Falcon.Targeting." + sensor, "SetActive"));
                    int index = code.IndexOf(call);
                    int offset = sensor == "Radar" ? (final ? 0x08 : 0x6c) : (final ? 0x15 : 0x79);
                    Require(call.Offset == offset && call.OpCode == Mono.Cecil.Cil.OpCodes.Callvirt, "Native disable call moved");
                    Require(code[index - 3].OpCode == Mono.Cecil.Cil.OpCodes.Ldarg_0
                        && code[index - 2].OpCode == Mono.Cecil.Cil.OpCodes.Call
                        && Calls(code[index - 2], aircraft.FullName, "get_" + sensor)
                        && code[index - 1].OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_0, "Native disable expression changed");
                }
                if (final)
                {
                    Require(code.Single(i => Calls(i, "Falcon.Effects.DamageEffectsByHP", "CleanUpEffects")).Offset == 0x21, "Damage effects cleanup changed");
                    Require(code.Single(i => Calls(i, "UnityEngine.Object", "Destroy")).Offset == 0x2d, "Root destruction changed");
                }
                else
                {
                    Require(code.Single(i => Calls(i, "Falcon.UniversalAircraft.UniEngine", "ClearOwnedParts")).Offset == 0x39, "Engine-part cleanup changed");
                    Require(code.Single(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stsfld).Offset == 0x1c, "Origin unsubscribe changed");
                    var handler = method.Body.ExceptionHandlers.Single();
                    Require(handler.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Finally
                        && handler.TryStart.Offset == 0x2e && handler.TryEnd.Offset == 0x4a
                        && handler.HandlerStart.Offset == 0x4a && handler.HandlerEnd.Offset == 0x59, "Enumerator finally changed");
                }
            }
        }
        var targets = (IEnumerable<MethodBase>)typeof(NativeAircraftCleanupPatch).GetMethod("TargetMethods", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
        Require(targets.SequenceEqual(new MethodBase[] { Destroy, FinalDestroy }), "Patch targets more than the two cleanup methods");
        Console.WriteLine("Native metadata verified: SHA256 5DA3CCAA...; MVID 483b3962-4275-468c-8379-68682a482c9a; field-backed managed sensors; 4 exact disable calls");
    }

#if NATIVE_AIRCRAFT_CLEANUP_OWNERSHIP_FIXTURE
    private static UniAircraft OwnedAircraft(bool hasRadar = true, bool hasWarning = true)
    {
        var aircraft = new UniAircraft();
        var radar = new Radar { OwnTarget = aircraft.Target };
        if (hasRadar) aircraft.Radar = radar;
        if (hasWarning) aircraft.ThreatWarning = new ThreatWarning { OwnRadar = radar };
        return aircraft;
    }
    private static List<CodeInstruction> Site(string sensor, bool active = false)
    {
        var type = sensor == "Radar" ? typeof(Radar) : typeof(ThreatWarning);
        return new List<CodeInstruction> {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(typeof(UniAircraft), sensor)),
            new CodeInstruction(active ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
            new CodeInstruction(OpCodes.Callvirt, AccessTools.Method(type, "SetActive", new[] { typeof(bool) }))
        };
    }
    private static List<CodeInstruction> Sites()
    { var code = Site("Radar"); code.AddRange(Site("ThreatWarning")); code.Add(new CodeInstruction(OpCodes.Ret)); return code; }

    private static void RejectShape(Action<List<CodeInstruction>> change)
    {
        var code = Sites(); change(code);
        var opcodes = code.Select(c => c.opcode).ToArray();
        var operands = code.Select(c => c.operand).ToArray();
        var labels = code.Select(c => c.labels.ToArray()).ToArray();
        var blocks = code.Select(c => c.blocks.Select(b => Tuple.Create(b.blockType, b.catchType)).ToArray()).ToArray();
        bool rejected = false;
        try { Transform(code, Destroy); }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected, "Unverified callsite was accepted");
        Require(code.Select(c => c.opcode).SequenceEqual(opcodes) && code.Select(c => c.operand).SequenceEqual(operands), "Failed validation mutated input");
        for (int i = 0; i < code.Count; i++)
            Require(code[i].labels.SequenceEqual(labels[i]) && code[i].blocks.Select(b => Tuple.Create(b.blockType, b.catchType)).SequenceEqual(blocks[i]),
                "Failed validation mutated labels or exception boundaries");
    }

    private static void BeforeNull(bool final, bool radarMissing)
    {
        var aircraft = OwnedAircraft(!radarMissing, radarMissing);
        bool threw = false;
        try { aircraft.Cleanup(final); } catch (NullReferenceException) { threw = true; }
        Require(threw, "Unpatched missing sensor failed to reproduce NullReferenceException");
        if (final) Require(aircraft.EffectsCleaned == 0 && aircraft.RootDestroyed == 0, "Baseline unexpectedly finished cleanup");
        else Require(aircraft.OriginUnsubscribed == 1 && aircraft.PartsCleared == 1, "Baseline preceding cleanup changed");
        if (radarMissing) Require(aircraft.ThreatWarning.Active && aircraft.ThreatWarning.Calls == 0, "Baseline unexpectedly reached RWR cleanup");
    }

    private static void AfterNull(bool final, bool hasRadar, bool hasWarning)
    {
        var aircraft = OwnedAircraft(hasRadar, hasWarning);
        var radar = aircraft.Radar;
        var warning = aircraft.ThreatWarning;
        aircraft.Cleanup(final);
        Require(ReferenceEquals(aircraft.Radar, radar) && ReferenceEquals(aircraft.ThreatWarning, warning), "Cleanup synthesized/replaced a sensor");
        Require(radar == null || (!radar.Active && radar.Calls == 1), "Valid radar disable changed");
        Require(warning == null || (!warning.Active && warning.Calls == 1), "Valid RWR disable changed");
        if (final) Require(aircraft.EffectsCleaned == 1 && aircraft.RootDestroyed == 1 && aircraft.PartsCleared == 0, "Later native cleanup did not run exactly once");
        else Require(aircraft.OriginUnsubscribed == 1 && aircraft.PartsCleared == 1 && aircraft.RootDestroyed == 0, "Preceding native cleanup changed");
    }

    private static void Propagate(bool final, bool radarFailure)
    {
        var sentinel = new InvalidOperationException("sensor failure must remain visible");
        var aircraft = OwnedAircraft();
        aircraft.Radar.Failure = radarFailure ? sentinel : null;
        aircraft.ThreatWarning.Failure = radarFailure ? null : sentinel;
        Exception seen = null;
        try { aircraft.Cleanup(final); } catch (Exception error) { seen = error; }
        Require(ReferenceEquals(seen, sentinel), "A valid sensor exception was swallowed or replaced");
        Require(aircraft.EffectsCleaned == 0 && aircraft.RootDestroyed == 0, "Cleanup continued after a real sensor failure");
        Require(aircraft.Radar.Calls == 1 && aircraft.ThreatWarning.Calls == (radarFailure ? 0 : 1), "Native failure ordering changed");
    }

    private static void RegisterLocked(Radar radar, Target lockedTarget)
    {
        radar.Active = true;
        radar.LockedTarget = lockedTarget;
        radar.DetectedTargets.Add(lockedTarget);
        Radar.ActiveRadars.Add(radar);
        if (!Radar.RadarLocked.TryGetValue(lockedTarget, out var locked))
            Radar.RadarLocked.Add(lockedTarget, locked = new HashSet<Radar>());
        locked.Add(radar);
        if (!Radar.RadarTracking.TryGetValue(lockedTarget, out var tracking))
            Radar.RadarTracking.Add(lockedTarget, tracking = new HashSet<Radar>());
        tracking.Add(radar);
    }

    private static void CleanupContinued(UniAircraft aircraft, bool final, bool warningOwned = true)
    {
        Require(aircraft.ThreatWarning.Active == !warningOwned && aircraft.ThreatWarning.Calls == (warningOwned ? 1 : 0),
            "Warning cleanup did not respect its independent ownership");
        Require(final
            ? aircraft.EffectsCleaned == 1 && aircraft.RootDestroyed == 1 && aircraft.OriginUnsubscribed == 0 && aircraft.PartsCleared == 0
            : aircraft.EffectsCleaned == 0 && aircraft.RootDestroyed == 0 && aircraft.OriginUnsubscribed == 1 && aircraft.PartsCleared == 1,
            "Native cleanup outside the sensor call changed");
    }

    // Compare every state touched by native Radar.DeactivateRadar/ResetRadar.
    // A third, unrelated sensor shares the target's lock/tracking registrations.
    private static void OwnershipControl(bool final, bool foreign, int targetState, bool retiringDestroyed)
    {
        var retiring = OwnedAircraft();
        var other = OwnedAircraft();
        retiring.Destroyed = retiringDestroyed;
        retiring.Target.Destroyed = other.Target.Destroyed = (targetState & 1) != 0;
        retiring.Target.deferredDestroy = other.Target.deferredDestroy = (targetState & 2) != 0;
        var radar = foreign ? other.Radar : retiring.Radar;
        retiring.Radar = radar;
        var control = OwnedAircraft().Radar;
        var lockedTarget = new Target();
        RegisterLocked(radar, lockedTarget);
        RegisterLocked(control, lockedTarget);
        var activeBefore = Radar.ActiveRadars.ToArray();
        var tracking = Radar.RadarTracking[lockedTarget];
        var locked = Radar.RadarLocked[lockedTarget];
        int equalityBefore = UnityEngine.Object.EqualityCalls;
        retiring.Cleanup(final);
        Console.WriteLine("STATE " + (final ? "FinalDestroy" : "OnDestroy") + " foreign=" + foreign + " targetState=" + targetState
            + " retiringDestroyed=" + retiringDestroyed + " active=" + radar.Active + " locked=" + ReferenceEquals(radar.LockedTarget, lockedTarget)
            + " detected=" + radar.DetectedTargets.Count + " activeRegistrations=" + Radar.ActiveRadars.Count(r => ReferenceEquals(r, radar))
            + " lockRegistered=" + locked.Contains(radar) + " trackingRegistered=" + tracking.Contains(radar) + " calls=" + radar.Calls);
        Require(UnityEngine.Object.EqualityCalls == equalityBefore, "Cleanup consulted Unity liveness/equality instead of managed ownership identity");
        Require(ReferenceEquals(retiring.Radar, radar), "Cleanup created/replaced/sanitized the radar reference");
        Require(control.Active && control.Calls == 0 && ReferenceEquals(control.LockedTarget, lockedTarget)
            && control.DetectedTargets.SetEquals(new[] { lockedTarget }) && Radar.ActiveRadars.Contains(control)
            && locked.Contains(control) && tracking.Contains(control), "Unrelated sensor state changed");
        Require(ReferenceEquals(Radar.RadarLocked[lockedTarget], locked) && ReferenceEquals(Radar.RadarTracking[lockedTarget], tracking),
            "Shared registration sets were replaced");
        if (foreign)
        {
            Require(radar.Active && radar.Calls == 0, "Retiring A deactivated B's foreign radar");
            Require(ReferenceEquals(radar.LockedTarget, lockedTarget) && radar.DetectedTargets.SetEquals(new[] { lockedTarget }), "Foreign lock/detections cleared");
            Require(Radar.ActiveRadars.SequenceEqual(activeBefore) && locked.SetEquals(new[] { radar, control })
                && tracking.SetEquals(new[] { radar, control }), "Foreign active/lock/tracking registrations changed");
            Require(ReferenceEquals(other.Radar, radar) && other.ThreatWarning.Active && other.ThreatWarning.Calls == 0, "Foreign aircraft or warning state changed");
        }
        else
        {
            Require(!radar.Active && radar.Calls == 1, "Owned radar shutdown was skipped for destroyed/deferred ownship");
            Require(ReferenceEquals(radar.LockedTarget, null) && radar.DetectedTargets.Count == 0, "Owned radar native reset was skipped");
            Require(Radar.ActiveRadars.SequenceEqual(activeBefore.Where(r => !ReferenceEquals(r, radar)))
                && locked.SetEquals(new[] { control }) && tracking.SetEquals(new[] { control }), "Owned radar native deregistration was skipped");
        }
        CleanupContinued(retiring, final);
    }

    private static void MissingOwnership(bool final, bool missingTarget, bool missingOwnship)
    {
        var retiring = OwnedAircraft();
        var radar = retiring.Radar;
        if (missingTarget) retiring.Target = null;
        if (missingOwnship) radar.OwnTarget = null;
        var lockedTarget = new Target();
        RegisterLocked(radar, lockedTarget);
        retiring.Cleanup(final);
        Require(radar.Active && radar.Calls == 0 && ReferenceEquals(radar.LockedTarget, lockedTarget)
            && radar.DetectedTargets.Contains(lockedTarget) && Radar.ActiveRadars.Contains(radar)
            && Radar.RadarLocked[lockedTarget].Contains(radar) && Radar.RadarTracking[lockedTarget].Contains(radar),
            "Absent ownership evidence authorized a sensor shutdown (including null/null)");
        CleanupContinued(retiring, final, false);
    }

    private static void SeedWarning(ThreatWarning warning, Radar threat)
    {
        warning.Threats.Add(threat);
        warning.PendingRadarRemovals.Add(threat);
        var missile = new object();
        warning.Missiles.Add(missile);
        warning.PendingMissileRemovals.Add(missile);
        warning.WasNewThreatDetectedLastRefresh = true;
    }

    private static void WarningOwnership(bool final, bool foreign, int radarField, int targetState, bool destroyedRoot)
    {
        var retiring = OwnedAircraft();
        var other = OwnedAircraft();
        var control = OwnedAircraft();
        var ownRadar = retiring.Radar;
        var warning = foreign ? other.ThreatWarning : retiring.ThreatWarning;
        retiring.ThreatWarning = warning;
        // The warning's owner link, not the potentially missing/foreign aircraft
        // Radar property or the threat it detects, determines cleanup ownership.
        retiring.Radar = radarField == 0 ? ownRadar : radarField == 1 ? other.Radar : null;
        retiring.Target.Destroyed = other.Target.Destroyed = (targetState & 1) != 0;
        retiring.Target.deferredDestroy = other.Target.deferredDestroy = (targetState & 2) != 0;
        retiring.Destroyed = destroyedRoot;
        SeedWarning(warning, ownRadar);
        SeedWarning(control.ThreatWarning, ownRadar);
        var threats = warning.Threats;
        var missiles = warning.Missiles;
        var missile = missiles.Single();
        var owner = warning.OwnRadar;
        var activeBefore = retiring.Radar;
        int equalityBefore = UnityEngine.Object.EqualityCalls;
        retiring.Cleanup(final);
        Console.WriteLine("WARNING " + (final ? "FinalDestroy" : "OnDestroy") + " foreign=" + foreign
            + " aircraftRadar=" + radarField + " targetState=" + targetState + " destroyedRoot=" + destroyedRoot
            + " active=" + warning.Active + " threats=" + warning.Threats.Count + " calls=" + warning.Calls);
        Require(UnityEngine.Object.EqualityCalls == equalityBefore, "Warning ownership used Unity equality/liveness");
        Require(ReferenceEquals(retiring.ThreatWarning, warning) && ReferenceEquals(retiring.Radar, activeBefore)
            && ReferenceEquals(warning.OwnRadar, owner) && ReferenceEquals(warning.Threats, threats)
            && ReferenceEquals(warning.Missiles, missiles), "Cleanup replaced or rebound a helper or collection");
        Require(warning.Active == foreign && warning.Calls == (foreign ? 0 : 1), "Foreign warning disabled or owned warning skipped");
        Require(warning.Threats.SetEquals(foreign ? new[] { ownRadar } : new Radar[0])
            && warning.PendingRadarRemovals.SequenceEqual(foreign ? new[] { ownRadar } : new Radar[0])
            && warning.PendingMissileRemovals.SequenceEqual(foreign ? new[] { missile } : new object[0]),
            "Warning threats or pending removals changed contrary to ownership");
        Require(warning.Missiles.SetEquals(new[] { missile }) && warning.WasNewThreatDetectedLastRefresh,
            "Cleanup changed warning state that native Reset retains");
        Require(control.ThreatWarning.Active && control.ThreatWarning.Calls == 0
            && control.ThreatWarning.Threats.SetEquals(new[] { ownRadar })
            && control.ThreatWarning.PendingRadarRemovals.SequenceEqual(new[] { ownRadar })
            && control.ThreatWarning.PendingMissileRemovals.Count == 1 && control.ThreatWarning.Missiles.Count == 1,
            "Unrelated warning helper changed");
        bool retireOwnRadar = radarField == 0 || !foreign;
        Require(ownRadar.Calls == (retireOwnRadar ? 1 : 0) && ownRadar.Active == !retireOwnRadar
            && other.Radar.Calls == 0 && other.Radar.Active, "Warning cleanup deactivated a radar through the wrong link");
        CleanupContinued(retiring, final, !foreign);
    }

    private enum RadarPair
    {
        NullMainOwnedPaired,
        ForeignMainOwnedPaired,
        OwnedMainForeignPaired,
        SameOwnedInstance,
        DistinctOwnedInstances,
        NullNullOwnershipRefusesBoth
    }

    // Run through both Harmony-patched cleanup methods, with real registrations
    // in the sensor boundary. Missing/foreign main references must not strand a
    // separately retained owned radar; sharing a target's sets must not erase
    // another aircraft's registration. Healthy identical sensors disable once.
    private static void PairedRadarOwnership(bool final, RadarPair pair, int targetState)
    {
        var retiring = OwnedAircraft();
        var other = OwnedAircraft();
        var control = OwnedAircraft();
        var owner = retiring.Target;
        owner.Destroyed = other.Target.Destroyed = (targetState & 1) != 0;
        owner.deferredDestroy = other.Target.deferredDestroy = (targetState & 2) != 0;
        retiring.Destroyed = (targetState & 1) != 0;
        var main = retiring.Radar;
        var paired = retiring.ThreatWarning.OwnRadar;
        bool mainOwned = true, pairedOwned = true;
        switch (pair)
        {
            case RadarPair.NullMainOwnedPaired:
                main = null; mainOwned = false; break;
            case RadarPair.ForeignMainOwnedPaired:
                main = other.Radar; mainOwned = false; break;
            case RadarPair.OwnedMainForeignPaired:
                retiring.ThreatWarning = other.ThreatWarning;
                paired = other.Radar; pairedOwned = false; break;
            case RadarPair.DistinctOwnedInstances:
                paired = new Radar { OwnTarget = owner }; break;
            case RadarPair.NullNullOwnershipRefusesBoth:
                retiring.Target = null;
                main.OwnTarget = null;
                paired = new Radar { OwnTarget = null };
                mainOwned = pairedOwned = false; break;
        }
        retiring.Radar = main;
        var warning = retiring.ThreatWarning;
        warning.OwnRadar = paired;
        var lockedTarget = new Target();
        var radars = new[] { main, paired, other.Radar, control.Radar }.Where(r => r != null).Distinct().ToArray();
        var retired = new[] { mainOwned ? main : null, pairedOwned ? paired : null }.Where(r => r != null).Distinct().ToArray();
        foreach (var radar in radars) RegisterLocked(radar, lockedTarget);
        SeedWarning(warning, control.Radar);
        if (!ReferenceEquals(warning, other.ThreatWarning)) SeedWarning(other.ThreatWarning, control.Radar);
        SeedWarning(control.ThreatWarning, other.Radar);
        var active = Radar.ActiveRadars;
        var locked = Radar.RadarLocked[lockedTarget];
        var tracking = Radar.RadarTracking[lockedTarget];
        var detections = radars.Select(r => r.DetectedTargets).ToArray();
        var threats = warning.Threats;
        var pendingRadars = warning.PendingRadarRemovals;
        var pendingMissiles = warning.PendingMissileRemovals;
        var missiles = warning.Missiles;
        var missile = missiles.Single();
        int equalityBefore = UnityEngine.Object.EqualityCalls;
        retiring.Cleanup(final);
        Console.WriteLine("PAIRED " + (final ? "FinalDestroy" : "OnDestroy") + " pair=" + pair + " targetState=" + targetState
            + " mainCalls=" + (main == null ? "null" : main.Calls.ToString()) + " pairedCalls=" + paired.Calls
            + " pairedActive=" + paired.Active + " pairedLocked=" + ReferenceEquals(paired.LockedTarget, lockedTarget)
            + " pairedTracking=" + tracking.Contains(paired) + " pairedRegistered=" + active.Contains(paired)
            + " warningActive=" + warning.Active + " warningThreats=" + warning.Threats.Count);
        Require(UnityEngine.Object.EqualityCalls == equalityBefore, "Paired cleanup consulted Unity liveness instead of reference identity");
        Require(ReferenceEquals(retiring.Radar, main) && ReferenceEquals(retiring.ThreatWarning, warning)
            && ReferenceEquals(warning.OwnRadar, paired) && ReferenceEquals(retiring.Target, pair == RadarPair.NullNullOwnershipRefusesBoth ? null : owner),
            "Paired cleanup replaced an aircraft, target or sensor link");
        Require(ReferenceEquals(Radar.ActiveRadars, active) && ReferenceEquals(Radar.RadarLocked[lockedTarget], locked)
            && ReferenceEquals(Radar.RadarTracking[lockedTarget], tracking), "Paired cleanup replaced shared registration collections");
        Require(ReferenceEquals(warning.Threats, threats) && ReferenceEquals(warning.PendingRadarRemovals, pendingRadars)
            && ReferenceEquals(warning.PendingMissileRemovals, pendingMissiles) && ReferenceEquals(warning.Missiles, missiles),
            "Paired cleanup replaced warning collections");
        Require(warning.Active == !pairedOwned && warning.Calls == (pairedOwned ? 1 : 0)
            && threats.SetEquals(pairedOwned ? new Radar[0] : new[] { control.Radar })
            && pendingRadars.SequenceEqual(pairedOwned ? new Radar[0] : new[] { control.Radar })
            && pendingMissiles.SequenceEqual(pairedOwned ? new object[0] : new[] { missile }),
            "Paired warning was not cleared exactly when owned");
        Require(missiles.SetEquals(new[] { missile }) && warning.WasNewThreatDetectedLastRefresh,
            "Paired cleanup changed warning state retained by real native Reset");
        Require(other.ThreatWarning.Active && other.ThreatWarning.Calls == 0
            && other.ThreatWarning.Threats.SetEquals(new[] { control.Radar })
            && other.ThreatWarning.PendingRadarRemovals.SequenceEqual(new[] { control.Radar })
            && other.ThreatWarning.PendingMissileRemovals.SequenceEqual(other.ThreatWarning.Missiles)
            && other.ThreatWarning.Missiles.Count == 1 && other.ThreatWarning.WasNewThreatDetectedLastRefresh,
            "Paired cleanup changed the foreign aircraft's warning");
        Require(control.ThreatWarning.Active && control.ThreatWarning.Calls == 0
            && control.ThreatWarning.Threats.SetEquals(new[] { other.Radar })
            && control.ThreatWarning.PendingRadarRemovals.SequenceEqual(new[] { other.Radar })
            && control.ThreatWarning.PendingMissileRemovals.SequenceEqual(control.ThreatWarning.Missiles)
            && control.ThreatWarning.Missiles.Count == 1 && control.ThreatWarning.WasNewThreatDetectedLastRefresh,
            "Paired cleanup changed an unrelated warning");
        CleanupContinued(retiring, final, pairedOwned);
        Require(retiring.PartsFinally == (final ? 0 : 1) && retiring.EffectsFinally == (final ? 1 : 0),
            "Paired cleanup changed native finally execution");
        for (int i = 0; i < radars.Length; i++)
        {
            var radar = radars[i];
            bool owned = retired.Contains(radar);
            string role = ReferenceEquals(radar, paired) ? "paired" : ReferenceEquals(radar, main) ? "main" : "unrelated";
            Require(radar.Active == !owned && radar.Calls == (owned ? 1 : 0), role + " radar was not disabled exactly once when owned");
            Require(ReferenceEquals(radar.LockedTarget, owned ? null : lockedTarget)
                && ReferenceEquals(radar.DetectedTargets, detections[i])
                && radar.DetectedTargets.SetEquals(owned ? new Target[0] : new[] { lockedTarget }),
                role + " radar lock/detection state violates ownership");
            Require(active.Count(r => ReferenceEquals(r, radar)) == (owned ? 0 : 1)
                && locked.Contains(radar) == !owned && tracking.Contains(radar) == !owned,
                role + " radar active/lock/tracking registrations violate ownership");
        }
        var remaining = radars.Where(r => !retired.Contains(r)).ToArray();
        Require(active.SequenceEqual(remaining) && locked.SetEquals(remaining) && tracking.SetEquals(remaining),
            "Paired cleanup changed unrelated registration order or membership");
    }

    private static void MissingWarningOwnership(bool final, int absence)
    {
        var retiring = OwnedAircraft();
        var warning = retiring.ThreatWarning;
        var threat = new Radar();
        SeedWarning(warning, threat);
        if ((absence & 1) != 0) retiring.Target = null;
        if ((absence & 2) != 0) warning.OwnRadar.OwnTarget = null;
        if ((absence & 4) != 0) warning.OwnRadar = null;
        var owner = warning.OwnRadar;
        int equalityBefore = UnityEngine.Object.EqualityCalls;
        retiring.Cleanup(final);
        Require(warning.Active && warning.Calls == 0 && warning.Threats.SetEquals(new[] { threat })
            && warning.PendingRadarRemovals.SequenceEqual(new[] { threat }) && warning.PendingMissileRemovals.Count == 1
            && warning.Missiles.Count == 1 && warning.WasNewThreatDetectedLastRefresh,
            "Missing ownership evidence allowed warning cleanup");
        Require(ReferenceEquals(warning.OwnRadar, owner) && UnityEngine.Object.EqualityCalls == equalityBefore,
            "Missing owner was rebound or checked with Unity equality");
        CleanupContinued(retiring, final, false);
    }
#endif

    // Select the compiled wrapper by its sensor parameter. The archived candidate
    // has a two-argument warning wrapper; all behavioral expectations stay identical.
    private static void InvokeWarning(ThreatWarning warning, bool active, UniAircraft retiring)
    {
        var wrapper = typeof(NativeAircraftCleanupPatch).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(m => m.GetParameters().Length >= 2 && m.GetParameters()[0].ParameterType == typeof(ThreatWarning));
        try { wrapper.Invoke(null, wrapper.GetParameters().Length == 3
            ? new object[] { warning, active, retiring } : new object[] { warning, active }); }
        catch (TargetInvocationException error) { throw error.InnerException; }
    }

#if NATIVE_AIRCRAFT_CLEANUP_OWNERSHIP_NATIVE_CHECK
    private static T Empty<T>() { return (T)FormatterServices.GetUninitializedObject(typeof(T)); }

    // Execute the actual native managed warning implementation on inert managed
    // objects. No Unity constructor, equality operator, radar method or ECall runs.
    private static void RealWarningOwnership(int identity)
    {
        var retiring = Empty<UniAircraft>(); retiring.Target = Empty<Target>();
        var radar = Empty<Radar>(); var threat = Empty<Radar>();
        var target = identity == 1 ? Empty<Target>() : retiring.Target;
        if (identity == 2 || identity == 4 || identity == 6) retiring.Target = null;
        if (identity == 3 || identity == 4) target = null;
        typeof(Radar).GetField("<OwnTarget>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(radar, target);
        var warning = new ThreatWarning(identity == 5 || identity == 6 ? null : radar);
        warning.SetActive(true);
        warning.Threats.Add(threat);
        var missiles = typeof(ThreatWarning).GetField("Missiles").GetValue(warning);
        // A null sentinel proves collection retention without invoking Unity's
        // GetHashCode/Equals on a Munition. Radar threats are real managed objects.
        object missile = null;
        missiles.GetType().GetMethod("Add").Invoke(missiles, new[] { missile });
        var radarsToRemove = (System.Collections.IList)typeof(ThreatWarning).GetField("toRemoveRadars", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(warning);
        var missilesToRemove = (System.Collections.IList)typeof(ThreatWarning).GetField("toRemoveMissiles", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(warning);
        radarsToRemove.Add(threat); missilesToRemove.Add(missile);
        warning.WasNewThreatDetectedLastRefresh = true;
        var threats = warning.Threats; var ownRadar = warning.OwnRadar;
        if (identity == 7) retiring = null;
        InvokeWarning(warning, false, retiring);
        bool owned = identity == 0;
        Console.WriteLine("REAL WARNING identity=" + identity + " active=" + warning.IsActive + " threats=" + warning.Threats.Count
            + " pendingRadars=" + radarsToRemove.Count + " pendingMissiles=" + missilesToRemove.Count);
        Require(warning.IsActive == !owned, "Actual managed warning active state violates ownership");
        Require(warning.Threats.SetEquals(owned ? new Radar[0] : new[] { threat })
            && radarsToRemove.Count == (owned ? 0 : 1) && missilesToRemove.Count == (owned ? 0 : 1),
            "Actual managed warning threats/pending removals violate ownership");
        Require(ReferenceEquals(warning.OwnRadar, ownRadar) && ReferenceEquals(warning.Threats, threats)
            && ReferenceEquals(typeof(ThreatWarning).GetField("Missiles").GetValue(warning), missiles), "Actual warning references changed");
        Require((int)missiles.GetType().GetProperty("Count").GetValue(missiles, null) == 1
            && (bool)missiles.GetType().GetMethod("Contains").Invoke(missiles, new[] { missile })
            && warning.WasNewThreatDetectedLastRefresh, "Actual native retained state changed");
    }
#endif

    public static int Main(string[] args)
    {
        var cases = new List<KeyValuePair<string, Action>>();
        Action<string, Action> add = (name, action) => cases.Add(new KeyValuePair<string, Action>(name, action));
        add("ExactNativeMetadataAndTargets", () => NativeShape(args[0]));
        add("OnDestroyChangesOnlyTwoCalls", () => ExactRewrite(Destroy));
        add("FinalDestroyChangesOnlyTwoCalls", () => ExactRewrite(FinalDestroy));
#if NATIVE_AIRCRAFT_CLEANUP_OWNERSHIP_NATIVE_CHECK
        if (args.Contains("--managed-warning"))
        {
            // Keep real-IL rewriting on the CLR used by Harmony's test boundary.
            cases.RemoveRange(1, 2);
            for (int identity = 0; identity <= 7; identity++)
            {
                int value = identity;
                add("RealManagedWarningOwnership_" + value, () => RealWarningOwnership(value));
            }
            add("RealManagedNullWarning", () => { InvokeWarning(null, false, Empty<UniAircraft>()); InvokeWarning(null, false, null); Require(true, "Null warning"); });
        }
#endif
#if NATIVE_AIRCRAFT_CLEANUP_OWNERSHIP_FIXTURE
        add("FakeNullModelDistinguishesReferenceIdentity", () => {
            var first = new Target { Destroyed = true }; var second = new Target { Destroyed = true };
            var alive = new Target(); var same = first;
            Require(first == null && null == first && first == same && first != second && alive != null,
                "Fake-null scaffold does not distinguish managed identity and Unity liveness");
            Require(!ReferenceEquals(first, null) && !ReferenceEquals(first, second), "Managed fake-null identity changed");
        });
        foreach (bool final in new[] { false, true })
            foreach (bool radarMissing in new[] { false, true })
            {
                bool f = final, r = radarMissing;
                add("Before_" + (f ? "FinalDestroy" : "OnDestroy") + "_Missing" + (r ? "Radar" : "Warning"), () => BeforeNull(f, r));
            }
        add("MissingRadarCallRejected", () => RejectShape(c => c.RemoveRange(0, 4)));
        add("MissingWarningCallRejected", () => RejectShape(c => c.RemoveRange(4, 4)));
        add("DuplicateRadarCallRejected", () => RejectShape(c => c.InsertRange(0, Site("Radar"))));
        add("DuplicateWarningCallRejected", () => RejectShape(c => c.InsertRange(0, Site("ThreatWarning"))));
        add("TrueInsteadOfFalseRejected", () => RejectShape(c => c[2].opcode = OpCodes.Ldc_I4_1));
        add("DifferentReceiverRejected", () => RejectShape(c => c[0].opcode = OpCodes.Ldarg_1));
        add("DifferentGetterRejected", () => RejectShape(c => c[1].operand = AccessTools.PropertyGetter(typeof(UniAircraft), "ThreatWarning")));
        add("DifferentFalseEncodingRejected", () => RejectShape(c => { c[2].opcode = OpCodes.Ldc_I4_S; c[2].operand = (sbyte)0; }));
        add("DirectCallInsteadOfCallvirtRejected", () => RejectShape(c => c[3].opcode = OpCodes.Call));
        var il = new DynamicMethod("Labels", typeof(void), Type.EmptyTypes).GetILGenerator();
        foreach (int slot in new[] { 1, 2, 3, 5, 6, 7 })
        {
            int index = slot;
            add("InteriorBranchRejected_" + index, () => RejectShape(c => c[index].labels.Add(il.DefineLabel())));
            add("InteriorExceptionBoundaryRejected_" + index, () => RejectShape(c => c[index].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock))));
        }
        add("OtherTargetRejected", () => {
            bool rejected = false;
            try { Transform(Sites(), typeof(UniAircraft).GetMethod("Cleanup")); } catch (InvalidOperationException) { rejected = true; }
            Require(rejected, "Unrelated method was patched");
        });
        add("NullTargetMethodRejected", () => {
            bool rejected = false;
            try { Transform(Sites(), null); } catch (InvalidOperationException) { rejected = true; }
            Require(rejected, "Null target was patched");
        });
        add("ReversedSensorCallOrderPreserved", () => {
            var code = Site("ThreatWarning"); code.AddRange(Site("Radar")); code.Add(new CodeInstruction(OpCodes.Ret));
            var after = Transform(code, Destroy);
            Require(after.Count == code.Count + 2, "Unexpected reversed-site instruction count");
            Require(after[4].opcode == OpCodes.Call && ((MethodInfo)after[4].operand).GetParameters()[0].ParameterType == typeof(ThreatWarning), "Warning wrapper moved or overwritten");
            Require(after[9].opcode == OpCodes.Call && ((MethodInfo)after[9].operand).GetParameters()[0].ParameterType == typeof(Radar), "Radar wrapper moved or overwritten");
            Require(after[3].opcode == OpCodes.Ldarg_0 && after[8].opcode == OpCodes.Ldarg_0, "Both reversed sites must receive their retiring owner");
            ExactRewrite(code, Destroy);
        });
        add("StartLabelsBlocksAndUnrelatedTrueCallPreserved", () => {
            var code = Sites(); code[0].labels.Add(il.DefineLabel()); code[0].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
            code[4].labels.Add(il.DefineLabel()); code[4].blocks.Add(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock));
            var trueCall = Site("Radar", true); code.InsertRange(0, trueCall);
            var warningTrue = Site("ThreatWarning", true); code.InsertRange(0, warningTrue);
            ExactRewrite(code, Destroy);
            var after = Transform(code, Destroy);
            Require(warningTrue.Concat(trueCall).Select(c => c.opcode).SequenceEqual(after.Take(8).Select(c => c.opcode))
                && warningTrue.Concat(trueCall).Select(c => c.operand).SequenceEqual(after.Take(8).Select(c => c.operand)), "Activation call rewritten");
            Require(after[8].labels.SequenceEqual(code[8].labels) && after[8].blocks.SequenceEqual(code[8].blocks)
                && after[13].labels.SequenceEqual(code[12].labels) && after[13].blocks.SequenceEqual(code[12].blocks), "Start metadata dropped");
        });
        add("InstallActualHarmonyPatchOnManagedFixture", () => {
            var harmony = new Harmony("TCAMP.Tests.NativeAircraftCleanupOwnership");
            var patched = harmony.CreateClassProcessor(typeof(NativeAircraftCleanupPatch)).Patch();
            Require(patched.Count == 2, "Harmony did not install both cleanup transpilers");
        });
        foreach (bool final in new[] { false, true })
        {
            bool f = final;
            foreach (bool radar in new[] { false, true })
                foreach (bool warning in new[] { false, true })
                {
                    bool r = radar, w = warning;
                    add("After_" + (f ? "FinalDestroy" : "OnDestroy") + "_Radar" + r + "_Warning" + w, () => AfterNull(f, r, w));
                }
            foreach (bool radarFailure in new[] { false, true })
            {
                bool r = radarFailure;
                add("SensorExceptionPropagates_" + (f ? "FinalDestroy" : "OnDestroy") + "_" + (r ? "Radar" : "Warning"), () => Propagate(f, r));
            }
        }
        add("EarlierNativeCleanupExceptionPropagates", () => {
            var sentinel = new InvalidOperationException("parts failure");
            var aircraft = new UniAircraft { PartsFailure = sentinel };
            Exception seen = null;
            try { aircraft.Cleanup(false); } catch (Exception error) { seen = error; }
            Require(ReferenceEquals(seen, sentinel) && aircraft.OriginUnsubscribed == 1 && aircraft.PartsCleared == 0, "Earlier native exception hidden");
            Require(aircraft.PartsFinally == 1, "Earlier native finally did not execute");
        });
        add("LaterNativeCleanupExceptionPropagates", () => {
            var sentinel = new InvalidOperationException("effects failure");
            var aircraft = new UniAircraft { EffectsFailure = sentinel };
            Exception seen = null;
            try { aircraft.Cleanup(true); } catch (Exception error) { seen = error; }
            Require(ReferenceEquals(seen, sentinel) && aircraft.RootDestroyed == 0, "Later native exception hidden");
            Require(aircraft.EffectsFinally == 1, "Later native finally did not execute");
        });
        add("FinalDestroyThenOnDestroyKeepsBothNativeDisableCalls", () => {
            var aircraft = OwnedAircraft();
            aircraft.Cleanup(true); aircraft.Cleanup(false);
            Require(aircraft.Radar.Calls == 2 && aircraft.ThreatWarning.Calls == 2 && aircraft.RootDestroyed == 1
                && aircraft.EffectsCleaned == 1 && aircraft.OriginUnsubscribed == 1 && aircraft.PartsCleared == 1, "Repeated native cleanup lifecycle changed");
        });
        foreach (bool final in new[] { false, true })
        {
            bool f = final;
            foreach (RadarPair pair in Enum.GetValues(typeof(RadarPair)))
                foreach (int targetState in pair == RadarPair.NullNullOwnershipRefusesBoth ? new[] { 0 } : new[] { 0, 1, 2, 3 })
                {
                    RadarPair p = pair;
                    int state = targetState;
                    add("PairedRadar_" + (f ? "FinalDestroy" : "OnDestroy") + "_" + p + "_TargetState" + state,
                        () => PairedRadarOwnership(f, p, state));
                }
            add("NativeBranchSkipsSensors_" + f, () => {
                var aircraft = OwnedAircraft(); aircraft.SkipSensors = true;
                aircraft.Cleanup(f);
                Require(aircraft.Radar.Calls == 0 && aircraft.ThreatWarning.Calls == 0
                    && aircraft.Radar.Active && aircraft.ThreatWarning.Active, "Native branch no longer skips both sensors");
                Require(aircraft.RootDestroyed == 0 && aircraft.EffectsFinally == 0
                    && aircraft.PartsFinally == (f ? 0 : 1), "Surrounding branch/finally behavior changed");
            });
            foreach (bool foreign in new[] { false, true })
            {
                bool foreignWarning = foreign;
                add("NativeBranchDirectlyToWarning_" + f + "_Foreign" + foreignWarning, () => {
                    var aircraft = OwnedAircraft(); aircraft.SkipRadar = true;
                    if (foreignWarning) aircraft.ThreatWarning = OwnedAircraft().ThreatWarning;
                    SeedWarning(aircraft.ThreatWarning, aircraft.Radar);
                    aircraft.Cleanup(f);
                    Require(aircraft.Radar.Active && aircraft.Radar.Calls == 0, "Branch did not skip radar");
                    Require(aircraft.ThreatWarning.Threats.Count == (foreignWarning ? 1 : 0), "Branch entered warning with the wrong owner stack");
                    CleanupContinued(aircraft, f, !foreignWarning);
                });
            }
            foreach (bool foreignWarning in new[] { false, true })
                foreach (int radarField in new[] { 0, 1, 2 })
                    foreach (int targetState in new[] { 0, 1, 2, 3 })
                        foreach (bool destroyedRoot in new[] { false, true })
                        {
                            bool foreign = foreignWarning, root = destroyedRoot;
                            int radar = radarField, state = targetState;
                            add("WarningOwnership_" + f + "_Foreign" + foreign + "_Radar" + radar + "_Target" + state + "_Root" + root,
                                () => WarningOwnership(f, foreign, radar, state, root));
                        }
            foreach (int absence in new[] { 1, 2, 3, 4, 5 })
            {
                int a = absence;
                add("MissingWarningOwnership_" + f + "_" + a, () => MissingWarningOwnership(f, a));
            }
            add("ForeignWarningFailureIsNeverInvoked_" + f, () => {
                var retiring = OwnedAircraft(); var other = OwnedAircraft();
                retiring.ThreatWarning = other.ThreatWarning;
                SeedWarning(other.ThreatWarning, retiring.Radar);
                other.ThreatWarning.Failure = new InvalidOperationException("Foreign warning must not be invoked");
                retiring.Cleanup(f);
                Require(other.ThreatWarning.Threats.Count == 1 && other.ThreatWarning.Active
                    && other.ThreatWarning.Calls == 0, "Foreign warning method invoked");
                CleanupContinued(retiring, f, false);
            });
            foreach (bool foreign in new[] { false, true })
                foreach (int targetState in new[] { 0, 1, 2, 3 })
                    foreach (bool retiringDestroyed in new[] { false, true })
                    {
                        bool foreignSensor = foreign, deadRoot = retiringDestroyed;
                        int state = targetState;
                        add("Ownership_" + (f ? "FinalDestroy" : "OnDestroy") + "_Foreign" + foreignSensor + "_TargetState" + state + "_DestroyedRoot" + deadRoot,
                            () => OwnershipControl(f, foreignSensor, state, deadRoot));
                    }
            foreach (int absence in new[] { 1, 2, 3 })
            {
                int a = absence;
                add("MissingOwnership_" + (f ? "FinalDestroy" : "OnDestroy") + "_" + a, () => MissingOwnership(f, (a & 1) != 0, (a & 2) != 0));
            }
            add("ForeignSensorFailureIsNeverInvoked_" + (f ? "FinalDestroy" : "OnDestroy"), () => {
                var retiring = OwnedAircraft();
                var foreignRadar = OwnedAircraft().Radar;
                foreignRadar.Failure = new InvalidOperationException("Foreign sensor must not be invoked");
                retiring.Radar = foreignRadar;
                retiring.Cleanup(f);
                Require(foreignRadar.Active && foreignRadar.Calls == 0, "Foreign sensor method invoked");
                CleanupContinued(retiring, f);
            });
        }
        add("ForeignSensorSurvivesFinalDestroyThenOnDestroy", () => {
            var retiring = OwnedAircraft();
            var foreignRadar = OwnedAircraft().Radar;
            retiring.Radar = foreignRadar;
            var lockedTarget = new Target();
            RegisterLocked(foreignRadar, lockedTarget);
            retiring.Cleanup(true);
            retiring.Destroyed = true;
            retiring.Target.Destroyed = true;
            retiring.Target.deferredDestroy = true;
            retiring.Cleanup(false);
            Require(foreignRadar.Active && foreignRadar.Calls == 0 && ReferenceEquals(foreignRadar.LockedTarget, lockedTarget)
                && Radar.ActiveRadars.Contains(foreignRadar) && Radar.RadarLocked[lockedTarget].Contains(foreignRadar)
                && Radar.RadarTracking[lockedTarget].Contains(foreignRadar), "Foreign sensor changed over the full native teardown lifecycle");
            Require(retiring.ThreatWarning.Calls == 2 && retiring.RootDestroyed == 1 && retiring.EffectsCleaned == 1
                && retiring.PartsCleared == 1 && retiring.OriginUnsubscribed == 1, "Repeated foreign-sensor cleanup changed other native work");
        });
        add("NullRetiringAircraftCannotOwnWarning", () => {
            var warning = OwnedAircraft().ThreatWarning; SeedWarning(warning, new Radar());
            InvokeWarning(warning, false, null);
            Require(warning.Active && warning.Calls == 0 && warning.Threats.Count == 1, "Null aircraft authorized warning cleanup");
        });
        add("NullWarningIsHarmless", () => { InvokeWarning(null, false, OwnedAircraft()); InvokeWarning(null, false, null); Require(true, "Null wrapper"); });
        add("ForeignWarningSurvivesFullTeardownAndOwnedWarningStillResets", () => {
            var retiring = OwnedAircraft(); var other = OwnedAircraft();
            retiring.ThreatWarning = other.ThreatWarning;
            SeedWarning(other.ThreatWarning, retiring.Radar);
            retiring.Cleanup(true);
            retiring.Destroyed = retiring.Target.Destroyed = other.Target.Destroyed = true;
            retiring.Target.deferredDestroy = true;
            retiring.Cleanup(false);
            Require(other.ThreatWarning.Active && other.ThreatWarning.Calls == 0 && other.ThreatWarning.Threats.Count == 1,
                "Foreign warning changed during two-stage teardown");
            var owned = OwnedAircraft(); SeedWarning(owned.ThreatWarning, new Radar());
            owned.Cleanup(true); owned.Destroyed = owned.Target.Destroyed = true; owned.Cleanup(false);
            Require(!owned.ThreatWarning.Active && owned.ThreatWarning.Calls == 2 && owned.ThreatWarning.Threats.Count == 0
                && owned.PartsFinally == 1 && owned.EffectsFinally == 1, "Owned warning teardown or native finally changed");
        });
#endif
        int failed = 0;
        foreach (var test in cases)
        {
#if NATIVE_AIRCRAFT_CLEANUP_OWNERSHIP_FIXTURE
            Radar.ActiveRadars.Clear(); Radar.RadarLocked.Clear(); Radar.RadarTracking.Clear();
            UnityEngine.Object.EqualityCalls = 0;
#endif
            int assertionsBefore = assertions;
            try { test.Value(); Console.WriteLine("PASS " + test.Key); }
            catch (Exception error) { failed++; Console.WriteLine("FAIL " + test.Key + ": " + error); }
            finally { Console.WriteLine("CASE ASSERTIONS " + test.Key + ": " + (assertions - assertionsBefore)); }
        }
        Console.WriteLine("RESULT " + (cases.Count - failed) + " passed; " + failed + " failed; " + assertions + " assertions. No Unity/game execution.");
        return failed == 0 ? 0 : 1;
    }
}
#endif
