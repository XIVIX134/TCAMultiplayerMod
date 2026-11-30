#if NATIVE_AIRCRAFT_CLEANUP_FIXTURE || NATIVE_AIRCRAFT_CLEANUP_NATIVE_CHECK
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using HarmonyLib;
using Mono.Cecil;
using TCAMultiplayer.Patches;

#if NATIVE_AIRCRAFT_CLEANUP_FIXTURE
// Engine boundaries only. The actual production transpiler and the repository's
// real Harmony assembly are used, including patching these managed methods.
namespace Falcon.Targeting
{
    public class Target { }
    public class Radar
    {
        public Target OwnTarget { get; set; }
        public bool Active = true;
        public int Calls;
        public Exception Failure;
        public void SetActive(bool value) { Calls++; if (Failure != null) throw Failure; Active = value; }
    }
    public class ThreatWarning
    {
        public Radar OwnRadar;
        public readonly HashSet<Radar> Threats = new HashSet<Radar>();
        public bool Active = true;
        public int Calls;
        public Exception Failure;
        public void SetActive(bool value) { Calls++; if (Failure != null) throw Failure; Active = value; if (!value) Threats.Clear(); }
    }
}
namespace Falcon.UniversalAircraft
{
    public class UniAircraft
    {
        public Target Target = new Target();
        public Radar Radar { get; set; }
        public ThreatWarning ThreatWarning { get; set; }
        public int OriginUnsubscribed, PartsCleared, EffectsCleaned, RootDestroyed;
        public Exception PartsFailure, EffectsFailure;
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OnDestroy()
        {
            OriginUnsubscribed++;
            if (PartsFailure != null) throw PartsFailure;
            PartsCleared++;
            Radar.SetActive(false);
            ThreatWarning.SetActive(false);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FinalDestroyAircraft()
        {
            Radar.SetActive(false);
            ThreatWarning.SetActive(false);
            if (EffectsFailure != null) throw EffectsFailure;
            EffectsCleaned++;
            RootDestroyed++;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Cleanup(bool final) { if (final) FinalDestroyAircraft(); else OnDestroy(); }
    }
}
#endif

public static class NativeAircraftCleanupFixtureTests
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

#if NATIVE_AIRCRAFT_CLEANUP_FIXTURE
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
#endif

    public static int Main(string[] args)
    {
        var cases = new List<KeyValuePair<string, Action>>();
        Action<string, Action> add = (name, action) => cases.Add(new KeyValuePair<string, Action>(name, action));
        add("ExactNativeMetadataAndTargets", () => NativeShape(args[0]));
        add("OnDestroyChangesOnlyTwoCalls", () => ExactRewrite(Destroy));
        add("FinalDestroyChangesOnlyTwoCalls", () => ExactRewrite(FinalDestroy));
#if NATIVE_AIRCRAFT_CLEANUP_FIXTURE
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
        add("StartLabelsBlocksAndUnrelatedTrueCallPreserved", () => {
            var code = Sites(); code[0].labels.Add(il.DefineLabel()); code[0].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
            var trueCall = Site("Radar", true); code.InsertRange(0, trueCall);
            var after = Transform(code, Destroy);
            Require(trueCall.Select(c => c.opcode).SequenceEqual(after.Take(4).Select(c => c.opcode))
                && trueCall.Select(c => c.operand).SequenceEqual(after.Take(4).Select(c => c.operand)), "Activation call rewritten");
            Require(after[4].labels.SequenceEqual(code[4].labels) && after[4].blocks.SequenceEqual(code[4].blocks), "Start metadata dropped");
        });
        add("InstallActualHarmonyPatchOnManagedFixture", () => {
            var harmony = new Harmony("TCAMP.Tests.NativeAircraftCleanup");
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
        });
        add("LaterNativeCleanupExceptionPropagates", () => {
            var sentinel = new InvalidOperationException("effects failure");
            var aircraft = new UniAircraft { EffectsFailure = sentinel };
            Exception seen = null;
            try { aircraft.Cleanup(true); } catch (Exception error) { seen = error; }
            Require(ReferenceEquals(seen, sentinel) && aircraft.RootDestroyed == 0, "Later native exception hidden");
        });
        foreach (bool final in new[] { false, true })
        {
            bool f = final;
            add("ForeignWarningSurvives_" + f, () => {
                var retiring = OwnedAircraft(); var other = OwnedAircraft();
                retiring.ThreatWarning = other.ThreatWarning;
                other.ThreatWarning.Threats.Add(retiring.Radar);
                retiring.Cleanup(f);
                Require(other.ThreatWarning.Active && other.ThreatWarning.Calls == 0
                    && other.ThreatWarning.Threats.SetEquals(new[] { retiring.Radar }), "Foreign warning was disabled or reset");
                Require(!retiring.Radar.Active && retiring.Radar.Calls == 1 && other.Radar.Active && other.Radar.Calls == 0,
                    "Independent radar cleanup changed");
            });
            add("OwnedWarningResets_" + f, () => {
                var retiring = OwnedAircraft(); retiring.ThreatWarning.Threats.Add(new Radar());
                retiring.Cleanup(f);
                Require(!retiring.ThreatWarning.Active && retiring.ThreatWarning.Calls == 1
                    && retiring.ThreatWarning.Threats.Count == 0, "Owned warning was not disabled and reset");
            });
        }
        add("FinalDestroyThenOnDestroyKeepsBothNativeDisableCalls", () => {
            var aircraft = OwnedAircraft();
            aircraft.Cleanup(true); aircraft.Cleanup(false);
            Require(aircraft.Radar.Calls == 2 && aircraft.ThreatWarning.Calls == 2 && aircraft.RootDestroyed == 1
                && aircraft.EffectsCleaned == 1 && aircraft.OriginUnsubscribed == 1 && aircraft.PartsCleared == 1, "Repeated native cleanup lifecycle changed");
        });
#endif
        int failed = 0;
        foreach (var test in cases)
        {
            try { test.Value(); Console.WriteLine("PASS " + test.Key); }
            catch (Exception error) { failed++; Console.WriteLine("FAIL " + test.Key + ": " + error); }
        }
        Console.WriteLine("RESULT " + (cases.Count - failed) + " passed; " + failed + " failed; " + assertions + " assertions. No Unity/game execution.");
        return failed == 0 ? 0 : 1;
    }
}
#endif
