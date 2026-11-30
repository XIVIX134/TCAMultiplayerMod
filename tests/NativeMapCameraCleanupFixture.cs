#if NATIVE_MAP_CAMERA_CLEANUP_FIXTURE
// Standalone CLR fixture only; see the companion script. The complete production
// patch is compiled unchanged. Cecil transplants the two exact 5DA3 method bodies
// into these boundaries. Neither the game assembly nor Unity code is executed.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Falcon.Game2.Arena2;
using Falcon.Game2.Arena2.UI;
using Falcon.Game2.Cameras;
using HarmonyLib;
using Mono.Cecil;
using Mono.Cecil.Cil;
using TCAMultiplayer.Patches;
using Cil = Mono.Cecil.Cil.OpCodes;
using Emit = System.Reflection.Emit.OpCodes;

namespace UnityEngine
{
    public class Object
    {
        public string Name;
        public bool NativeAlive = true;
        public Exception DestroyFailure;
        public Action OnDestroyRequest;
        public static bool operator ==(Object a, Object b)
        {
            bool an = ReferenceEquals(a, null), bn = ReferenceEquals(b, null);
            if (an && bn) return true;
            if (an) return !b.NativeAlive;
            if (bn) return !a.NativeAlive;
            return ReferenceEquals(a, b);
        }
        public static bool operator !=(Object a, Object b) { return !(a == b); }
        public override bool Equals(object value) { return ReferenceEquals(this, value); }
        public override int GetHashCode() { return RuntimeHelpers.GetHashCode(this); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Destroy(Object value)
        {
            Boundary.Events.Add("destroy:" + (ReferenceEquals(value, null) ? "null" : value.Name));
            if (ReferenceEquals(value, null)) return;
            if (value.DestroyFailure != null) throw value.DestroyFailure;
            Boundary.Requests.Add(value);
            value.OnDestroyRequest?.Invoke();
            // Deliberately only enqueue. Unity's actual deferred destruction,
            // parent/child retirement and callback scheduling are not simulated.
        }
        public static void Destroy(Object value, float delay) { throw new NotSupportedException("Wrong overload"); }
    }
    public class Component : Object
    {
        public GameObject Root;
        public Exception GetterFailure;
        public Action OnGet;
        public int GetterCalls;
        public GameObject gameObject
        {
            [MethodImpl(MethodImplOptions.NoInlining)] get
            {
                GetterCalls++;
                Boundary.Events.Add("get:" + Name);
                if (!NativeAlive) throw new NullReferenceException("Instrumented CLR-live/Unity-dead component");
                if (GetterFailure != null) throw GetterFailure;
                OnGet?.Invoke();
                return Root;
            }
        }
    }
    public class Behaviour : Component { }
    public class MonoBehaviour : Behaviour { }
    public class GameObject : Object
    {
        public object Parent;
        // Exact native GameObject getter returns this even when Unity-dead.
        public GameObject gameObject { [MethodImpl(MethodImplOptions.NoInlining)] get { return this; } }
    }
}
namespace Falcon
{
    public sealed class RewiredInputActionList
    {
        public Exception Failure;
        public int Calls;
        public void UnregisterAllActions()
        {
            Calls++;
            Boundary.Events.Add("unregister");
            if (Failure != null) throw Failure;
        }
    }
}
namespace Falcon.Game2.Arena2 { public sealed class StrategicTarget2 : UnityEngine.MonoBehaviour { } }
namespace Falcon.Game2.Arena2.UI
{
    public sealed class ArenaMapCursorArrow : UnityEngine.MonoBehaviour { public StrategicTarget2 Target; }
}
namespace Falcon.Game2.Cameras
{
    public sealed class FalconMapCamera : UnityEngine.MonoBehaviour
    {
        private Dictionary<StrategicTarget2, ArenaMapCursorArrow> TargetToMapCursor;
        private UnityEngine.GameObject MapCursor;
        private Falcon.RewiredInputActionList inputActionList = new Falcon.RewiredInputActionList();
        public Dictionary<StrategicTarget2, ArenaMapCursorArrow> Entries { get { return TargetToMapCursor; } set { TargetToMapCursor = value; } }
        public UnityEngine.GameObject Cursor { get { return MapCursor; } set { MapCursor = value; } }
        public Falcon.RewiredInputActionList Input { get { return inputActionList; } }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DestroyArrows() { throw new InvalidOperationException("Native IL was not transplanted"); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void OnDisable() { throw new InvalidOperationException("Native IL was not transplanted"); }
        [MethodImpl(MethodImplOptions.NoInlining)] public void Cleanup() { DestroyArrows(); }
        [MethodImpl(MethodImplOptions.NoInlining)] public void Disable() { OnDisable(); }
        private void DestroyArrows(int wrongOverload) { }
    }
}
public static class Boundary
{
    public static readonly List<string> Events = new List<string>();
    public static readonly List<UnityEngine.Object> Requests = new List<UnityEngine.Object>();
    public static int Disposals, Clears;
    public static void AfterDispose() { Disposals++; Events.Add("disposed"); }
    public static void AfterClear() { Clears++; Events.Add("cleared"); }
    public static void Reset() { Events.Clear(); Requests.Clear(); Disposals = Clears = 0; }
}

// A harmless gameplay-owned patch proves that real UnpatchSelf removed that
// owner. A second prefix on Cleanup tests owner isolation on the same method.
public static class GameplayWitness
{
    public static int BodyCalls, PrefixCalls, CleanupPrefixes;
    [MethodImpl(MethodImplOptions.NoInlining)] public static void Tick() { BodyCalls++; }
    public static void CleanupPrefix() { CleanupPrefixes++; }
}
[HarmonyPatch(typeof(GameplayWitness), nameof(GameplayWitness.Tick))]
internal static class GameplayWitnessPatch
{
    [HarmonyPrefix] private static void Prefix() { GameplayWitness.PrefixCalls++; }
}

public static class NativeMapCameraCleanupFixture
{
    private const string NativeHash = "5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B";
    private const string UnityHash = "E44B24A0F2C4C0545EE21B1DA7197BB8F7E791F4C00F454538EFD90E49409E62";
    private const string GameplayOwner = "com.tcamp.mod";
    private const string LifetimeOwner = "com.tcamp.mod.native-map-lifetime";
    private static int passed, failed, reproductions;
    private static bool candidate, observed;
    private static string phase = "";
    private static readonly MethodInfo Cleanup = AccessTools.DeclaredMethod(typeof(FalconMapCamera), "DestroyArrows", Type.EmptyTypes);
    private static readonly MethodInfo Disable = AccessTools.DeclaredMethod(typeof(FalconMapCamera), "OnDisable", Type.EmptyTypes);
    private static readonly MethodInfo Transpiler = AccessTools.DeclaredMethod(typeof(NativeMapCameraCleanupPatch), "Transpiler");
    private static readonly MethodInfo InstallMethod = AccessTools.DeclaredMethod(typeof(NativeMapCameraCleanupPatch), "Install", Type.EmptyTypes);
    private static string GuardOwner { get { return InstallMethod == null ? GameplayOwner : LifetimeOwner; } }
    private static readonly MethodInfo Getter = AccessTools.PropertyGetter(typeof(UnityEngine.Component), "gameObject");
    private static readonly MethodInfo Destroy = AccessTools.DeclaredMethod(typeof(UnityEngine.Object), "Destroy", new[] { typeof(UnityEngine.Object) });
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Case(string name, Action action)
    {
        Boundary.Reset();
        try { action(); passed++; Console.WriteLine("PASS " + phase + name); }
        catch (Exception error) { failed++; Console.WriteLine("FAIL " + phase + name + " " + error); }
    }
    private static Exception Capture(Action action)
    {
        try { action(); return null; } catch (Exception e) { return e; }
    }
    private static string Hash(byte[] bytes)
    {
        using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
    }
    private static MethodDefinition NativeMethod(ModuleDefinition module, string name)
    {
        return module.GetType(typeof(FalconMapCamera).FullName).Methods.Single(m => m.Name == name && m.Parameters.Count == 0);
    }
    private static string CanonicalType(TypeReference type)
    {
        var parameter = type as GenericParameter;
        if (parameter != null) return (parameter.Type == GenericParameterType.Method ? "!!" : "!") + parameter.Position;
        var generic = type as GenericInstanceType;
        if (generic != null) return generic.ElementType.FullName + "<" + string.Join(",", generic.GenericArguments.Select(CanonicalType)) + ">";
        return type.FullName;
    }
    private static string CanonicalMember(MemberReference member)
    {
        var method = member as MethodReference;
        if (method != null) return CanonicalType(method.ReturnType) + " " + CanonicalType(method.DeclaringType) + "::" + method.Name
            + "(" + string.Join(",", method.Parameters.Select(p => CanonicalType(p.ParameterType))) + ")";
        var field = member as FieldReference;
        if (field != null) return CanonicalType(field.FieldType) + " " + CanonicalType(field.DeclaringType) + "::" + field.Name;
        var type = member as TypeReference;
        return type == null ? member.FullName : CanonicalType(type);
    }
    private static string Fingerprint(MethodDefinition method, bool ignoreObservers = false)
    {
        var code = method.Body.Instructions.Where(i => !ignoreObservers || !IsObserver(i)).ToList();
        Func<Instruction, int> index = i => i == null ? -1 : code.IndexOf(i);
        Func<object, string> operand = o => o == null ? "" : o is Instruction ? "I" + index((Instruction)o)
            : o is VariableDefinition ? "V" + ((VariableDefinition)o).Index
            : o is MemberReference ? CanonicalMember((MemberReference)o) : o.ToString();
        return "locals=" + string.Join(";", method.Body.Variables.Select(v => v.VariableType.FullName))
            + "\ninit=" + method.Body.InitLocals + "\n" + string.Join("\n", code.Select(i => i.OpCode.Name + " " + operand(i.Operand)))
            + "\n" + string.Join("\n", method.Body.ExceptionHandlers.Select(e => e.HandlerType + " "
                + index(e.TryStart) + ":" + index(e.TryEnd) + ":" + index(e.HandlerStart) + ":" + index(e.HandlerEnd)));
    }
    private static bool IsObserver(Instruction instruction)
    {
        var m = instruction.Operand as MethodReference;
        return m != null && m.DeclaringType.FullName == typeof(Boundary).FullName && (m.Name == "AfterDispose" || m.Name == "AfterClear");
    }
    private static void ValidateNative(string gamePath, string unityPath)
    {
        Check(Hash(File.ReadAllBytes(gamePath)) == NativeHash, "Native reference SHA256 changed");
        Check(Hash(File.ReadAllBytes(unityPath)) == UnityHash, "Unity reference SHA256 changed");
        using (var game = AssemblyDefinition.ReadAssembly(gamePath))
        using (var unity = AssemblyDefinition.ReadAssembly(unityPath))
        {
            Check(game.MainModule.Mvid.ToString() == "483b3962-4275-468c-8379-68682a482c9a", "Native MVID changed");
            Check(unity.MainModule.Mvid.ToString() == "f07e5f68-ed2b-4769-8d43-49b644099efa", "Unity MVID changed");
            var cleanup = NativeMethod(game.MainModule, "DestroyArrows");
            Check(cleanup.MetadataToken.ToUInt32() == 0x06001770 && cleanup.RVA == 0x71910
                && cleanup.IsPrivate && !cleanup.IsStatic && cleanup.ReturnType.FullName == "System.Void"
                && cleanup.Body.CodeSize == 80 && cleanup.Body.Variables.Count == 2
                && cleanup.Body.Variables[1].VariableType.FullName == typeof(ArenaMapCursorArrow).FullName, "Native cleanup identity/shape changed");
            var code = cleanup.Body.Instructions;
            Check(string.Join(",", code.Select(i => i.OpCode.Name)) == "nop,nop,ldarg.0,ldfld,callvirt,callvirt,stloc.0,br.s,ldloca.s,call,stloc.1,ldloc.1,callvirt,call,nop,ldloca.s,call,brtrue.s,leave.s,ldloca.s,constrained.,callvirt,nop,endfinally,ldarg.0,ldfld,callvirt,nop,ret", "Native opcode stream changed");
            Check(((MethodReference)code[12].Operand).FullName == "UnityEngine.GameObject UnityEngine.Component::get_gameObject()"
                && code[12].Offset == 0x1e && ((MethodReference)code[13].Operand).FullName == "System.Void UnityEngine.Object::Destroy(UnityEngine.Object)"
                && code[13].Offset == 0x23 && ((MethodReference)code[26].Operand).Name == "Clear", "Native callsite changed");
            var eh = cleanup.Body.ExceptionHandlers.Single();
            Check(eh.HandlerType == ExceptionHandlerType.Finally && eh.TryStart.Offset == 0x13 && eh.TryEnd.Offset == 0x34
                && eh.HandlerStart.Offset == 0x34 && eh.HandlerEnd.Offset == 0x43, "Native finally changed");
            var disable = NativeMethod(game.MainModule, "OnDisable");
            Check(disable.MetadataToken.ToUInt32() == 0x06001766 && disable.Body.CodeSize == 38 && disable.Body.ExceptionHandlers.Count == 0, "Native callback changed");
            Check(string.Join(",", disable.Body.Instructions.Where(i => i.Operand is MethodReference).Select(i => ((MethodReference)i.Operand).FullName)) ==
                "System.Void Falcon.RewiredInputActionList::UnregisterAllActions(),UnityEngine.GameObject UnityEngine.GameObject::get_gameObject(),System.Void UnityEngine.Object::Destroy(UnityEngine.Object),System.Void Falcon.Game2.Cameras.FalconMapCamera::DestroyArrows()", "Native callback ordering changed");
            var component = unity.MainModule.GetType("UnityEngine.Component");
            var getter = component.Methods.Single(m => m.Name == "get_gameObject");
            Check(getter.MetadataToken.ToUInt32() == 0x06001ec7 && getter.Body.Instructions.Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "MarshalNotNull")
                && getter.Body.Instructions.Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "ThrowNullReferenceException"), "Native component getter no longer has diagnosed null boundary");
            var obj = unity.MainModule.GetType("UnityEngine.Object");
            var neq = obj.Methods.Single(m => m.Name == "op_Inequality");
            Check(neq.MetadataToken.ToUInt32() == 0x0600208a && neq.Body.Instructions.Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "CompareBaseObjects"), "Unity inequality changed");
            foreach (var method in new[] { cleanup, disable })
                Console.WriteLine("NATIVE " + method.FullName + " token=" + method.MetadataToken + " fingerprint=" + Hash(System.Text.Encoding.UTF8.GetBytes(Fingerprint(method))));
        }
    }

    // Transplant only these two bodies; all opcode/operand identities, branch
    // topology, locals, and exception regions are checked before and after write.
    // Framework Dictionary/Enumerator remain the real CLR implementation.
    private static Type RuntimeType(TypeReference type)
    {
        var generic = type as GenericInstanceType;
        if (generic != null) return RuntimeType(generic.ElementType).MakeGenericType(generic.GenericArguments.Select(RuntimeType).ToArray());
        string name = type.FullName.Replace('/', '+');
        return typeof(NativeMapCameraCleanupFixture).Assembly.GetType(name) ?? Type.GetType(name, true);
    }
    private static TypeReference MapType(ModuleDefinition module, TypeReference type)
    {
        return module.ImportReference(RuntimeType(type));
    }
    private static MethodReference MapMethod(ModuleDefinition module, MethodReference method)
    {
        var runtime = RuntimeType(method.DeclaringType);
        var parameterTypes = method.Parameters.Select(p => RuntimeType(p.ParameterType)).ToArray();
        var found = runtime.GetMethod(method.Name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly,
            null, parameterTypes, null);
        Check(found != null, "Unmapped native method " + method.FullName);
        return module.ImportReference(found);
    }
    private static void Transplant(string gamePath, string seedPath, string outputPath, string variant)
    {
        using (var native = AssemblyDefinition.ReadAssembly(gamePath))
        using (var assembly = AssemblyDefinition.ReadAssembly(seedPath))
        {
            var module = assembly.MainModule;
            foreach (string name in new[] { "DestroyArrows", "OnDisable" })
            {
                var source = NativeMethod(native.MainModule, name);
                var target = NativeMethod(module, name);
                target.Body = new Mono.Cecil.Cil.MethodBody(target) { InitLocals = source.Body.InitLocals, MaxStackSize = source.Body.MaxStackSize };
                foreach (var variable in source.Body.Variables) target.Body.Variables.Add(new VariableDefinition(MapType(module, variable.VariableType)));
                var mapping = source.Body.Instructions.ToDictionary(i => i, i => Instruction.Create(Cil.Nop));
                foreach (var instruction in source.Body.Instructions)
                {
                    var copy = mapping[instruction];
                    copy.OpCode = instruction.OpCode;
                    object value = instruction.Operand;
                    if (value is Instruction) value = mapping[(Instruction)value];
                    else if (value is VariableDefinition) value = target.Body.Variables[((VariableDefinition)value).Index];
                    else if (value is MethodReference) value = MapMethod(module, (MethodReference)value);
                    else if (value is FieldReference)
                    {
                        var field = (FieldReference)value;
                        value = module.GetType(field.DeclaringType.FullName).Fields.Single(f => f.Name == field.Name);
                    }
                    else if (value is TypeReference) value = MapType(module, (TypeReference)value);
                    else Check(value == null, "Unexpected operand in exact body: " + value);
                    copy.Operand = value;
                    target.Body.Instructions.Add(copy);
                }
                foreach (var handler in source.Body.ExceptionHandlers)
                    target.Body.ExceptionHandlers.Add(new Mono.Cecil.Cil.ExceptionHandler(handler.HandlerType) {
                        TryStart = mapping[handler.TryStart], TryEnd = mapping[handler.TryEnd],
                        HandlerStart = mapping[handler.HandlerStart], HandlerEnd = mapping[handler.HandlerEnd]
                    });
                File.WriteAllText(outputPath + "." + name + ".native-il.txt", Fingerprint(source));
                File.WriteAllText(outputPath + "." + name + ".prewrite-replay-il.txt", Fingerprint(target));
                Check(Fingerprint(source) == Fingerprint(target), "Transplant changed native semantics: " + name);
                if (name == "DestroyArrows" && variant == "observed")
                {
                    var processor = target.Body.GetILProcessor();
                    processor.InsertBefore(mapping[source.Body.Instructions.Single(i => i.Offset == 0x41)], Instruction.Create(Cil.Call, module.ImportReference(typeof(Boundary).GetMethod("AfterDispose"))));
                    processor.InsertBefore(mapping[source.Body.Instructions.Single(i => i.Offset == 0x4e)], Instruction.Create(Cil.Call, module.ImportReference(typeof(Boundary).GetMethod("AfterClear"))));
                    Check(Fingerprint(source) == Fingerprint(target, true), "Observation changed non-observer IL");
                }
                if (name == "DestroyArrows" && variant == "wrong-local")
                    target.Body.Variables[1].VariableType = module.ImportReference(typeof(UnityEngine.Component));
                File.WriteAllText(outputPath + "." + name + ".native-il.txt", Fingerprint(source));
            }
            // References imported from this executing seed must resolve within
            // the rewritten module; Cecil does this by assembly identity.
            assembly.Write(outputPath);
        }
        using (var native = AssemblyDefinition.ReadAssembly(gamePath))
        using (var rewritten = AssemblyDefinition.ReadAssembly(outputPath))
        {
            foreach (string name in new[] { "DestroyArrows", "OnDisable" })
            {
                var method = NativeMethod(rewritten.MainModule, name);
                File.WriteAllText(outputPath + "." + name + ".replay-il.txt", Fingerprint(method));
                if (variant != "wrong-local" || name != "DestroyArrows")
                    Check(Fingerprint(NativeMethod(native.MainModule, name)) == Fingerprint(method, variant == "observed"), "Serialized IL changed: " + name);
            }
            Check(!rewritten.MainModule.AssemblyReferences.Any(r => r.Name == "Assembly-CSharp" || r.Name.StartsWith("UnityEngine")), "Fixture accidentally references game/Unity execution");
        }
        Console.WriteLine("TRANSPLANT variant=" + variant + " output=" + outputPath + " SHA256=" + Hash(File.ReadAllBytes(outputPath)));
    }

    private static List<CodeInstruction> Transform(List<CodeInstruction> code, MethodBase method)
    {
        try { return ((IEnumerable<CodeInstruction>)Transpiler.Invoke(null, new object[] { code, method })).ToList(); }
        catch (TargetInvocationException error) { throw error.InnerException; }
    }
    private static List<CodeInstruction> Original() { return PatchProcessor.GetOriginalInstructions(Cleanup); }
    private static int Site(List<CodeInstruction> code) { return code.FindIndex(i => i.opcode == Emit.Callvirt && Equals(i.operand, Getter)); }
    private static string Description(CodeInstruction instruction)
    {
        return instruction.opcode + " " + instruction.operand + " labels=" + string.Join(",", instruction.labels.Select(l => l.GetHashCode()))
            + " blocks=" + string.Join(",", instruction.blocks.Select(b => b.blockType + ":" + b.catchType));
    }
    private static void Reject(string name, Action<List<CodeInstruction>, int> change)
    {
        Case("shape-reject/" + name, () => {
            var code = Original(); change(code, Site(code));
            var before = code.Select(Description).ToArray();
            var error = Capture(() => Transform(code, Cleanup));
            Check(error is InvalidOperationException, "Must reject with InvalidOperationException, got " + error);
            Check(before.SequenceEqual(code.Select(Description)), "Rejected input mutated");
        });
    }
    private static void ExactTransform(List<CodeInstruction> before)
    {
        int site = Site(before);
        var snapshot = before.Select(Description).ToArray();
        var after = Transform(before, Cleanup);
        Check(before.Count == after.Count && before.Select(Description).SequenceEqual(snapshot), "Transpiler modified input/count");
        for (int i = 0; i < before.Count; i++)
        {
            Check(before[i].labels.SequenceEqual(after[i].labels)
                && before[i].blocks.Select(b => b.blockType + ":" + b.catchType).SequenceEqual(after[i].blocks.Select(b => b.blockType + ":" + b.catchType)), "Control-flow metadata changed at " + i);
            if (i == site)
            {
                Check(!ReferenceEquals(before[i], after[i]) && after[i].opcode == Emit.Call, "Getter replacement was not cloned static call");
                var helper = after[i].operand as MethodInfo;
                Check(helper != null && helper.DeclaringType == typeof(NativeMapCameraCleanupPatch) && helper.Name == "DestroyArrowIfAlive"
                    && helper.ReturnType == typeof(void) && helper.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(ArenaMapCursorArrow) }), "Wrong helper stack contract");
            }
            else if (i == site + 1) Check(!ReferenceEquals(before[i], after[i]) && after[i].opcode == Emit.Nop && after[i].operand == null, "Destroy was not cloned nop");
            else Check(Description(before[i]) == Description(after[i]), "Unrelated instruction changed at " + i);
        }
        after[site].labels.Add(new DynamicMethod("label", typeof(void), Type.EmptyTypes).GetILGenerator().DefineLabel());
        after[site + 1].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
        Check(before.Select(Description).SequenceEqual(snapshot), "Replacement label/block collections alias input");
    }
    private static void ShapeCases()
    {
        Case("shape/exact-native-body-cloned-single-site", () => ExactTransform(Original()));
        Case("shape/preserve-receiver-and-unrelated-labels-blocks", () => {
            var code = Original(); int site = Site(code);
            var label = new DynamicMethod("label", typeof(void), Type.EmptyTypes).GetILGenerator().DefineLabel();
            code[site - 1].labels.Add(label);
            code[site - 1].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
            code[0].labels.Add(label);
            code[0].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginFinallyBlock));
            ExactTransform(code);
        });
        Case("shape-reject/null-target", () => Check(Capture(() => Transform(Original(), null)) is InvalidOperationException, "Null original accepted"));
        Case("shape-reject/wrong-target", () => Check(Capture(() => Transform(Original(), Disable)) is InvalidOperationException, "Wrong original accepted"));
        Case("shape-reject/wrong-target-overload", () => Check(Capture(() => Transform(Original(), AccessTools.DeclaredMethod(typeof(FalconMapCamera), "DestroyArrows", new[] { typeof(int) }))) is InvalidOperationException, "Wrong overload accepted"));
        Reject("missing", (c, i) => c[i].opcode = Emit.Nop);
        Reject("duplicate", (c, i) => c.AddRange(new[] { new CodeInstruction(Emit.Ldloc_1), new CodeInstruction(Emit.Callvirt, Getter), new CodeInstruction(Emit.Call, Destroy) }));
        Reject("duplicate-malformed", (c, i) => c.AddRange(new[] { new CodeInstruction(Emit.Ldloc_0), new CodeInstruction(Emit.Callvirt, Getter), new CodeInstruction(Emit.Call, Destroy) }));
        Reject("duplicate-alternate-call-opcode", (c, i) => c.AddRange(new[] { new CodeInstruction(Emit.Ldloc_1), new CodeInstruction(Emit.Call, Getter), new CodeInstruction(Emit.Call, Destroy) }));
        Reject("alternate-call-duplicate-before-valid-site", (c, i) => c.InsertRange(0, new[] { new CodeInstruction(Emit.Ldloc_1), new CodeInstruction(Emit.Call, Getter), new CodeInstruction(Emit.Call, Destroy) }));
        Reject("getter-at-final-instruction", (c, i) => c.Add(new CodeInstruction(Emit.Callvirt, Getter)));
        Reject("getter-at-first-instruction", (c, i) => c.Insert(0, new CodeInstruction(Emit.Callvirt, Getter)));
        Reject("wrong-receiver", (c, i) => c[i - 1].opcode = Emit.Ldloc_0);
        Reject("changed-receiver-opcode", (c, i) => { c[i - 1].opcode = Emit.Ldloc_S; c[i - 1].operand = (byte)1; });
        Reject("wrong-getter-owner", (c, i) => c[i].operand = AccessTools.PropertyGetter(typeof(UnityEngine.GameObject), "gameObject"));
        Reject("wrong-getter-opcode", (c, i) => c[i].opcode = Emit.Call);
        Reject("wrong-destroy-overload", (c, i) => c[i + 1].operand = AccessTools.DeclaredMethod(typeof(UnityEngine.Object), "Destroy", new[] { typeof(UnityEngine.Object), typeof(float) }));
        Reject("wrong-destroy-opcode", (c, i) => c[i + 1].opcode = Emit.Callvirt);
        Reject("nonadjacent-destroy", (c, i) => c.Insert(i + 1, new CodeInstruction(Emit.Nop)));
        foreach (int offset in new[] { 0, 1 })
        {
            int captured = offset;
            Reject("branch-midpoint-" + offset, (c, i) => c[i + captured].labels.Add(new DynamicMethod("label", typeof(void), Type.EmptyTypes).GetILGenerator().DefineLabel()));
            foreach (ExceptionBlockType kind in new[] { ExceptionBlockType.BeginExceptionBlock, ExceptionBlockType.BeginFinallyBlock, ExceptionBlockType.EndExceptionBlock })
            {
                var block = kind;
                Reject("EH-midpoint-" + offset + "-" + block, (c, i) => c[i + captured].blocks.Add(new ExceptionBlock(block)));
            }
        }
        Case("shape/OnDisable-original-unmodified", () => {
            var info = Harmony.GetPatchInfo(Disable);
            Check(info == null || !info.Owners.Contains(GuardOwner), "Fixture production guard patches OnDisable directly");
        });
    }

    private static ArenaMapCursorArrow Arrow(string name, bool alive = true)
    {
        return new ArenaMapCursorArrow { Name = name, NativeAlive = alive,
            Root = new UnityEngine.GameObject { Name = name + "/root" }, Target = new StrategicTarget2 { Name = name + "/target" } };
    }
    private static FalconMapCamera Camera(params ArenaMapCursorArrow[] arrows)
    {
        var camera = new FalconMapCamera { Cursor = new UnityEngine.GameObject { Name = "cursor" }, Entries = new Dictionary<StrategicTarget2, ArenaMapCursorArrow>() };
        foreach (var arrow in arrows) camera.Entries.Add(new StrategicTarget2(), arrow);
        // Do not assume a portable Dictionary enumeration order: prove the
        // intended stale-first/mixed ordering in this CLR before every scenario.
        Check(camera.Entries.Values.SequenceEqual(arrows), "Fixture dictionary enumeration order differs from requested order");
        return camera;
    }
    private static void Trace(string name, FalconMapCamera camera, Exception error)
    {
        Console.WriteLine("OBS " + phase + name + " mode=" + (candidate ? "candidate" : "baseline") + " observed=" + observed
            + " exception=" + (error == null ? "none" : error.GetType().FullName) + " remaining=" + (camera.Entries == null ? "null" : camera.Entries.Count.ToString())
            + " disposals=" + Boundary.Disposals + " clears=" + Boundary.Clears + " events=[" + string.Join(",", Boundary.Events) + "]");
    }
    private static void Counters(int disposal, int clear)
    {
        Check(Boundary.Disposals == (observed ? disposal : 0), "Finally/disposal observation mismatch");
        Check(Boundary.Clears == (observed ? clear : 0), "Clear observation mismatch");
    }
    private static void Recovery(string name, ArenaMapCursorArrow[] arrows, bool disable = false, Action<FalconMapCamera> setup = null)
    {
        Case("behavior/" + name, () => {
            var camera = Camera(arrows); var entries = camera.Entries;
            setup?.Invoke(camera);
            var error = Capture(disable ? (Action)camera.Disable : camera.Cleanup);
            Trace(name, camera, error);
            Check(ReferenceEquals(entries, camera.Entries), "Dictionary ownership/identity replaced");
            var stale = Array.FindIndex(arrows, a => ReferenceEquals(a, null) || !a.NativeAlive);
            if (!candidate && stale >= 0)
            {
                Check(error is NullReferenceException, "Baseline must fail on first stale/null arrow");
                Check(camera.Entries.Count == arrows.Length, "Baseline unexpectedly cleared dictionary");
                Check(Boundary.Requests.Count == stale + (disable ? 1 : 0), "Baseline reached a later arrow or skipped earlier live arrow");
                Counters(1, 0); reproductions++;
                Console.WriteLine("EXPECTED_BASELINE_FAILURE " + name + " laterValidRetained=" + arrows.Skip(stale + 1).Count(a => !ReferenceEquals(a, null) && a.NativeAlive));
            }
            else
            {
                Check(error == null, "Cleanup threw: " + error);
                Check(camera.Entries.Count == 0, "Dictionary was not cleared");
                var expected = arrows.Where(a => !ReferenceEquals(a, null) && a.NativeAlive).Select(a => (UnityEngine.Object)a.Root).ToList();
                if (disable) expected.Insert(0, camera.Cursor);
                Check(Boundary.Requests.SequenceEqual(expected), "Live owned destruction requests differ");
                Check(arrows.Where(a => !ReferenceEquals(a, null) && !a.NativeAlive).All(a => a.GetterCalls == 0), "Candidate dereferenced Unity-dead wrapper");
                Counters(1, 1);
            }
            Check(camera.Input.Calls == (disable ? 1 : 0), "Input callback behavior changed");
        });
    }
    private static void Propagation(string name, Action<FalconMapCamera, ArenaMapCursorArrow, ArenaMapCursorArrow, Exception> inject,
        Type exceptionType = null, bool disable = false, int disposed = 1, Exception markerOverride = null)
    {
        Case("propagation/" + name, () => {
            var first = Arrow("first"); var later = Arrow("later"); var camera = Camera(first, later);
            var marker = markerOverride ?? new ApplicationException("arbitrary-" + name);
            inject(camera, first, later, marker);
            var error = Capture(disable ? (Action)camera.Disable : camera.Cleanup);
            Trace(name, camera, error);
            Check(exceptionType == null ? ReferenceEquals(error, marker) : error != null && error.GetType() == exceptionType, "Unrelated exception swallowed/replaced: " + error);
            Counters(disposed, 0);
            Check(camera.Entries == null || camera.Entries.Count > 0, "Failure incorrectly forced dictionary Clear");
            Check(later.GetterCalls == 0 || name == "dictionary-null-at-clear", "Unrelated failure ran later arrow cleanup");
        });
    }
    private static void BehaviorCases()
    {
        Case("boundary/CLR-live-Unity-dead-witness", () => {
            var stale = Arrow("stale", false);
            Check(!ReferenceEquals(stale, null) && stale == null, "Null model lacks distinct CLR and Unity states");
            Check(Capture(() => { var unused = stale.gameObject; }) is NullReferenceException, "Stale getter must reproduce diagnosed boundary failure");
        });
        Recovery("all-live", new[] { Arrow("a"), Arrow("b"), Arrow("c") });
        Recovery("empty", new ArenaMapCursorArrow[0]);
        Recovery("null-first-later-live", new[] { null, Arrow("later") });
        Recovery("stale-first-later-live", new[] { Arrow("stale", false), Arrow("later") });
        Recovery("mixed-live-stale-null-live", new[] { Arrow("first"), Arrow("stale", false), null, Arrow("later") });
        Recovery("all-stale", new[] { Arrow("stale1", false), Arrow("stale2", false) });
        var reparented = Arrow("reparented"); reparented.Root.Parent = new object();
        Recovery("reparented-owned-live", new[] { reparented });
        var deadTarget = Arrow("dead-target"); deadTarget.Target.NativeAlive = false;
        Recovery("dead-target-owned-live", new[] { deadTarget });
        var nullTarget = Arrow("null-target"); nullTarget.Target = null;
        Recovery("null-target-owned-live", new[] { nullTarget });
        var duplicate = Arrow("duplicate"); Recovery("duplicate-value-deferred-destroy", new[] { duplicate, duplicate });
        Recovery("OnDisable-all-live", new[] { Arrow("a"), Arrow("b") }, true);
        Recovery("OnDisable-stale-first", new[] { Arrow("stale", false), Arrow("later") }, true);
        Recovery("OnDisable-dead-cursor-live-arrows", new[] { Arrow("live") }, true, c => c.Cursor.NativeAlive = false);
        foreach (bool viaDisable in new[] { false, true })
        {
            Case("behavior/repeated-" + (viaDisable ? "synthetic-OnDisable-callback" : "DestroyArrows"), () => {
                var camera = Camera(Arrow("a")); var entries = camera.Entries;
                for (int i = 0; i < 2; i++) { if (viaDisable) camera.Disable(); else camera.Cleanup(); }
                Check(camera.Entries.Count == 0 && ReferenceEquals(entries, camera.Entries), "Repeated cleanup replaced dictionary");
                Check(Boundary.Requests.Count == (viaDisable ? 3 : 1), "Repeated cleanup incorrectly repeated arrow destruction");
                Check(camera.Input.Calls == (viaDisable ? 2 : 0), "Repeated input cleanup changed"); Counters(2, 2);
            });
        }
        Case("behavior/repopulated-next-callback-not-native-OnEnable", () => {
            var camera = Camera(Arrow("old")); camera.Disable();
            var old = camera.Entries; var fresh = Arrow("new"); camera.Entries = new Dictionary<StrategicTarget2, ArenaMapCursorArrow> { { new StrategicTarget2(), fresh } };
            camera.Cursor = new UnityEngine.GameObject { Name = "new-cursor" }; camera.Disable();
            Check(old.Count == 0 && camera.Entries.Count == 0 && fresh.GetterCalls == 1 && camera.Input.Calls == 2, "Fresh callback retained/ignored entries"); Counters(2, 2);
        });
        foreach (bool inGetter in new[] { true, false })
        {
            var first = Arrow("first"); var later = Arrow("retired-during-callback");
            Action retire = () => later.NativeAlive = false;
            if (inGetter) first.OnGet = retire; else first.Root.OnDestroyRequest = retire;
            Recovery("callback-retires-next-" + (inGetter ? "getter" : "Destroy"), new[] { first, later, Arrow("last") });
        }
        Propagation("arbitrary-live-getter", (c, a, b, ex) => a.GetterFailure = ex);
        Propagation("arbitrary-Destroy", (c, a, b, ex) => a.Root.DestroyFailure = ex);
        Propagation("unrelated-live-getter-NRE", (c, a, b, ex) => a.GetterFailure = ex, markerOverride: new NullReferenceException("unrelated live getter failure"));
        Propagation("unrelated-Destroy-NRE", (c, a, b, ex) => a.Root.DestroyFailure = ex, markerOverride: new NullReferenceException("unrelated Destroy failure"));
        Propagation("dictionary-null-at-values", (c, a, b, ex) => c.Entries = null, typeof(NullReferenceException), disposed: 0);
        Propagation("dictionary-mutation", (c, a, b, ex) => a.Root.OnDestroyRequest = () => c.Entries.Add(new StrategicTarget2(), Arrow("added")), typeof(InvalidOperationException));
        Propagation("dictionary-null-at-clear", (c, a, b, ex) => b.Root.OnDestroyRequest = () => c.Entries = null, typeof(NullReferenceException));
        Propagation("input-unregister", (c, a, b, ex) => c.Input.Failure = ex, disable: true, disposed: 0);
        Propagation("cursor-Destroy", (c, a, b, ex) => c.Cursor.DestroyFailure = ex, disable: true, disposed: 0);
        Propagation("cursor-null", (c, a, b, ex) => c.Cursor = null, typeof(NullReferenceException), true, 0);
    }
    private static void InvokeInstall()
    {
        Check(InstallMethod != null, "Frozen source has no process-lifetime Install API");
        try { InstallMethod.Invoke(null, null); }
        catch (TargetInvocationException error) { throw error.InnerException; }
    }
    private static void InstallProductionGuard()
    {
        if (InstallMethod != null)
        {
            Console.WriteLine("INSTALL actual unchanged production Install; owner=" + LifetimeOwner);
            InvokeInstall();
        }
        else
        {
            // Only older frozen sources lack Install. Never fall back after an
            // Install failure, or synthesize a lifetime registration for them.
            Console.WriteLine("INSTALL frozen-source class-processor fallback; owner=" + GameplayOwner);
            new Harmony(GameplayOwner).CreateClassProcessor(typeof(NativeMapCameraCleanupPatch)).Patch();
        }
    }
    private static void AssertGuardOnly()
    {
        var targets = Harmony.GetAllPatchedMethods().Where(m => Harmony.GetPatchInfo(m).Transpilers.Any(p => p.PatchMethod == Transpiler)).ToArray();
        Check(targets.Length == 1 && targets[0] == Cleanup, "Wrong installed guard target set");
        var info = Harmony.GetPatchInfo(Cleanup);
        Check(info != null && info.Transpilers.Count == 1 && info.Transpilers[0].owner == GuardOwner
            && info.Transpilers[0].PatchMethod == Transpiler && info.Prefixes.Count == 0 && info.Postfixes.Count == 0 && info.Finalizers.Count == 0,
            "Guard ownership/count or native control flow changed");
        var callback = Harmony.GetPatchInfo(Disable);
        Check(callback == null || !callback.Owners.Contains(GuardOwner), "Guard patches OnDisable directly");
    }
    private static object LifetimeRegistration()
    {
        var field = AccessTools.DeclaredField(typeof(NativeMapCameraCleanupPatch), "_lifetimeHarmony");
        Check(field != null && field.FieldType == typeof(Harmony), "Production lifetime registration field missing");
        var value = field.GetValue(null);
        Check(value is Harmony && ((Harmony)value).Id == LifetimeOwner, "Wrong retained lifetime Harmony identity");
        return value;
    }
    private static void LifecycleCases()
    {
        var gameplay = new Harmony(GameplayOwner);
        Case("lifetime/repeated-Install-idempotent", () => {
            var registration = LifetimeRegistration();
            for (int i = 0; i < 4; i++) InvokeInstall();
            Check(ReferenceEquals(registration, LifetimeRegistration()), "Repeated Install replaced lifetime registration");
            AssertGuardOnly();
        });
        Case("lifetime/gameplay-PatchAll-has-independent-owner", () => {
            // Current source follows bootstrap's actual PatchAll. Archived
            // source was already class-processed once above: install only the
            // witness to avoid constructing an artificial duplicate old guard.
            if (InstallMethod != null) gameplay.PatchAll(typeof(NativeMapCameraCleanupFixture).Assembly);
            else gameplay.CreateClassProcessor(typeof(GameplayWitnessPatch)).Patch();
            GameplayWitness.BodyCalls = GameplayWitness.PrefixCalls = 0;
            GameplayWitness.Tick();
            Check(GameplayWitness.BodyCalls == 1 && GameplayWitness.PrefixCalls == 1, "Gameplay PatchAll witness was not installed");
            var guards = Harmony.GetPatchInfo(Cleanup).Transpilers.Where(p => p.PatchMethod == Transpiler).ToArray();
            Check(guards.Length == 1 && guards[0].owner == LifetimeOwner, "Gameplay owns cleanup guard; UnpatchSelf will remove it");
            Check(!typeof(NativeMapCameraCleanupPatch).IsDefined(typeof(HarmonyPatch), false), "Guard is still discoverable as a gameplay patch class");
        });
        Case("lifetime/gameplay-prefix-on-shared-cleanup-target", () => {
            gameplay.Patch(Cleanup, prefix: new HarmonyMethod(typeof(GameplayWitness).GetMethod(nameof(GameplayWitness.CleanupPrefix))));
            GameplayWitness.CleanupPrefixes = 0;
            var camera = Camera(Arrow("stale", false), Arrow("later"));
            camera.Cleanup();
            Check(GameplayWitness.CleanupPrefixes == 1 && camera.Entries.Count == 0, "Shared target owner witness or guard failed before unpatch");
            Counters(1, 1);
        });
        Case("lifetime/gameplay-UnpatchSelf-removes-only-gameplay", () => {
            gameplay.UnpatchSelf();
            Check(!Harmony.GetAllPatchedMethods().Any(m => Harmony.GetPatchInfo(m).Owners.Contains(GameplayOwner)), "Gameplay owner still patched after UnpatchSelf");
            int prefixes = GameplayWitness.PrefixCalls, bodies = GameplayWitness.BodyCalls;
            GameplayWitness.Tick();
            Check(GameplayWitness.PrefixCalls == prefixes && GameplayWitness.BodyCalls == bodies + 1, "Gameplay witness did not return to original body");
            AssertGuardOnly();
        });
        // Repeat all existing behavioral and unrelated-exception controls with
        // actual gameplay patches now removed. This forces the teardown-before-
        // callback order observed in native candidate02, without claiming Unity.
        phase = "after-gameplay-unpatch/";
        BehaviorCases();
        phase = "";
        Case("lifetime/repeated-Install-after-gameplay-disposal", () => {
            var registration = LifetimeRegistration();
            InvokeInstall(); InvokeInstall();
            Check(ReferenceEquals(registration, LifetimeRegistration()), "Post-disposal Install replaced registration");
            AssertGuardOnly();
            int prefixes = GameplayWitness.CleanupPrefixes;
            var camera = Camera(Arrow("stale", false), Arrow("later")); camera.Disable();
            Check(camera.Entries.Count == 0 && camera.Input.Calls == 1 && GameplayWitness.CleanupPrefixes == prefixes,
                "Late callback lost guard or resurrected gameplay prefix");
            Counters(1, 1);
        });
        Case("lifetime/no-retained-session-native-object-or-callback-field", () => {
            var fields = typeof(NativeMapCameraCleanupPatch).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            Check(fields.All(f => f.FieldType == typeof(Harmony) || f.FieldType == typeof(MethodInfo)), "Guard gained session, native object or callback state");
        });
    }
    public static int Main(string[] args)
    {
        try
        {
            if (args[0] == "transplant")
            {
                ValidateNative(args[1], args[2]); Transplant(args[1], args[3], args[4], args[5]); return 0;
            }
            candidate = args[0] == "candidate";
            observed = args[1] == "observed";
            Console.WriteLine("SCOPE CLR managed replay; exact native IL with mapped boundaries; real HarmonyX; no Unity, game, native lifecycle, shutdown-order or performance execution");
            Console.WriteLine("RUNTIME " + Environment.Version + " Harmony=" + typeof(Harmony).Assembly.FullName + " fixtureSHA256=" + Hash(File.ReadAllBytes(Assembly.GetExecutingAssembly().Location)));
            Case("native/hash-MVID-IL", () => ValidateNative(args[2], args[3]));
            if (args[1] == "wrong-local")
            {
                Case("shape-reject/wrong-local-type", () => Check(Capture(() => Transform(Original(), Cleanup)) is InvalidOperationException, "Changed local type accepted"));
            }
            else
            {
                if (candidate)
                {
                    ShapeCases();
                    Case("HarmonyX/install-unchanged-production-source", InstallProductionGuard);
                    Case("HarmonyX/only-DestroyArrows-one-transpiler", AssertGuardOnly);
                }
                BehaviorCases();
                if (candidate)
                {
                    LifecycleCases();
                    Case("HarmonyX/unpatch-restores-baseline-failure", () => {
                        // Test-only removal of the lifetime owner happens last.
                        // Production deliberately retains it until process exit.
                        new Harmony(GuardOwner).UnpatchSelf();
                        new Harmony(GameplayOwner).UnpatchSelf();
                        var camera = Camera(Arrow("stale", false), Arrow("later"));
                        Check(Capture(camera.Cleanup) is NullReferenceException && camera.Entries.Count == 2, "Unpatch failed to restore baseline");
                    });
                }
            }
            Console.WriteLine("TOTAL passed=" + passed + " failed=" + failed + " baselineReproductions=" + reproductions);
            return failed == 0 ? 0 : 1;
        }
        catch (Exception error) { Console.WriteLine("SETUP_FAILURE " + error); return 2; }
    }
}
#endif
