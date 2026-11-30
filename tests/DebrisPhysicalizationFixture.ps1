[CmdletBinding()]
param([string]$ReportPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('TCAMP-DebrisFixture-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Path]::GetPathRoot($fixtureRoot) -ine 'C:\') { throw 'Run this isolated managed fixture on C:.' }
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
$evidence = [ordered]@{ FixtureRoot = $fixtureRoot; Sources = @(); Compiler = @(); NativeReferenceCompiler = @(); Results = @(); ExitCode = $null }

# This fixture links the actual production prefix to managed Unity test doubles.
# Cecil inspects the real native assembly without executing it. No project build,
# shared bin/obj output, Unity process, game-copy file or settings is touched.
Copy-Item -LiteralPath (Join-Path $repository 'src/Patches/DebrisPhysicalizationPatch.cs') -Destination $fixtureRoot
Copy-Item -LiteralPath (Join-Path $repository 'libs/Mono.Cecil.dll') -Destination $fixtureRoot
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'DebrisFixture.cs'), @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace HarmonyLib
{
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class HarmonyPatch : Attribute
    {
        public Type Target; public string Method; public Type[] Arguments;
        public HarmonyPatch(Type target, string method, Type[] arguments)
        { Target = target; Method = method; Arguments = arguments; }
    }
}
namespace UnityEngine
{
    public class Transform { public Transform parent; }
    public class Rigidbody { public float mass, drag, velocity, angularVelocity; }
    public class GameObject
    {
        public int layer;
        public Transform transform = new Transform();
        public List<object> components = new List<object>();
        public int duplicateBodies, colliders, effects;
        public T GetComponent<T>() where T : class { return components.OfType<T>().FirstOrDefault(); }
        public T AddComponent<T>() where T : class, new()
        {
            // Unity logs a diagnostic and returns null on a second Rigidbody.
            if (typeof(T) == typeof(Rigidbody) && GetComponent<Rigidbody>() != null)
            { duplicateBodies++; return null; }
            var value = new T(); components.Add(value); return value;
        }
    }
}
namespace Falcon.Constants
{
    public static class LayerIDs
    { public static readonly Layer Debris = new Layer(); public class Layer { public int ID = 17; } }
}
namespace Falcon.Effects
{
    public class DebrisPart { public float TimeToLive; public object Trail; }
}
namespace Falcon.Utilities
{
    public static class Debris
    {
        public enum Effect { None, Random, Smoke, Fire, SmokeParticle }
        public static UnityEngine.Rigidbody SeparateAndPhysicalize(UnityEngine.GameObject debris,
            UnityEngine.Rigidbody parent, Effect effect, float drag, float maxSpeed, float maxAngularSpeed)
        { throw new NotSupportedException("The native helper is inspected with Cecil and replayed explicitly."); }
    }
}
public static class DebrisFixture
{
    private static readonly MethodInfo Prefix = typeof(TCAMultiplayer.Patches.DebrisPhysicalizationPatch)
        .GetMethod("Prefix", BindingFlags.Static | BindingFlags.NonPublic);
    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }
    private static bool RunPrefix(UnityEngine.GameObject obj, out UnityEngine.Rigidbody result)
    {
        var args = new object[] { obj, null };
        bool run = (bool)Prefix.Invoke(null, args);
        result = (UnityEngine.Rigidbody)args[1]; return run;
    }
    private static UnityEngine.Rigidbody Physicalize(UnityEngine.GameObject obj, UnityEngine.Rigidbody parent,
        Falcon.Utilities.Debris.Effect effect, bool patched)
    {
        UnityEngine.Rigidbody result;
        if (patched && !RunPrefix(obj, out result)) return result;
        // Managed replay of the inspected native helper's relevant side effects.
        // It is not native-runtime or Harmony-patch execution evidence.
        obj.layer = Falcon.Constants.LayerIDs.Debris.ID; obj.transform.parent = null;
        var body = obj.AddComponent<UnityEngine.Rigidbody>();
        if (body != null)
        { body.velocity = parent.velocity + 7; body.angularVelocity = 8; body.drag = .1f; body.mass = parent.mass * .1f; }
        obj.colliders++;
        object trail = null;
        if (effect != Falcon.Utilities.Debris.Effect.None) { obj.effects++; trail = new object(); }
        var part = obj.AddComponent<Falcon.Effects.DebrisPart>(); part.TimeToLive = 12; part.Trail = trail;
        return body;
    }
    private static void SharedF15Mesh(bool patched)
    {
        var obj = new UnityEngine.GameObject(); obj.transform.parent = new UnityEngine.Transform();
        var parent = new UnityEngine.Rigidbody { mass = 12000, velocity = 90 };
        var first = Physicalize(obj, parent, Falcon.Utilities.Debris.Effect.Fire, patched);
        var cleanup = obj.GetComponent<Falcon.Effects.DebrisPart>(); var trail = cleanup.Trail;
        cleanup.TimeToLive = 9; first.velocity = 105; first.angularVelocity = 3;
        var repeated = Physicalize(obj, parent, Falcon.Utilities.Debris.Effect.None, patched);
        if (!patched)
        {
            Require(obj.duplicateBodies == 1 && repeated == null && obj.colliders == 2
                && obj.components.OfType<Falcon.Effects.DebrisPart>().Count() == 2,
                "Native replay did not reproduce duplicate body, collider and cleanup attempts");
            return;
        }
        Require(ReferenceEquals(first, repeated), "Repeated conversion must return the same native body");
        Require(obj.duplicateBodies == 0 && obj.colliders == 1 && obj.effects == 1,
            "Repeat conversion recreated physics or effects");
        Require(obj.components.OfType<Falcon.Effects.DebrisPart>().Count() == 1
            && cleanup.TimeToLive == 9 && ReferenceEquals(cleanup.Trail, trail),
            "Repeat conversion reset native cleanup or lost the original fire trail");
        Require(first.velocity == 105 && first.angularVelocity == 3 && first.mass == 1200 && first.drag == .1f,
            "Native debris physics was reset or not initialized");
        Require(obj.transform.parent == null && obj.layer == Falcon.Constants.LayerIDs.Debris.ID,
            "Native detachment or debris layer was bypassed");
    }
    private static void IncompleteDebris(string kind)
    {
        var obj = new UnityEngine.GameObject();
        obj.layer = Falcon.Constants.LayerIDs.Debris.ID;
        if (kind != "body-only") obj.AddComponent<Falcon.Effects.DebrisPart>();
        if (kind != "marker-only") obj.AddComponent<UnityEngine.Rigidbody>();
        if (kind == "attached") obj.transform.parent = new UnityEngine.Transform();
        if (kind == "wrong-layer") obj.layer++;
        UnityEngine.Rigidbody result;
        Require(RunPrefix(obj, out result) && result == null,
            "Incomplete or attached state incorrectly bypassed native initialization: " + kind);
    }
    private static bool Calls(Instruction instruction, string owner, string name)
    { var member = instruction.Operand as MethodReference; return member != null && member.DeclaringType.FullName == owner && member.Name == name; }
    private static void NativeShape(string file)
    {
        using (var hash = SHA256.Create())
            Require(BitConverter.ToString(hash.ComputeHash(File.ReadAllBytes(file))).Replace("-", "") ==
                "5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B", "Wrong native reference hash");
        using (var assembly = AssemblyDefinition.ReadAssembly(file))
        {
            var module = assembly.MainModule;
            Require(module.Mvid.ToString() == "483b3962-4275-468c-8379-68682a482c9a", "Wrong native MVID");
            var debris = module.GetType("Falcon.Utilities.Debris");
            var methods = debris.Methods.Where(m => m.Name == "SeparateAndPhysicalize").ToArray();
            Require(methods.Length == 2, "Native helper overloads changed");
            var full = methods.Single(m => m.Parameters.Count == 6);
            Require(full.ReturnType.FullName == "UnityEngine.Rigidbody" && full.IsStatic, "Native target return/dispatch changed");
            var signature = full.Parameters.Select(p => p.ParameterType.FullName).ToArray();
            Require(string.Join(";", signature) == "UnityEngine.GameObject;UnityEngine.Rigidbody;Falcon.Utilities.Debris/Effect;System.Single;System.Single;System.Single",
                "Native six-argument helper signature changed");
            var target = (HarmonyLib.HarmonyPatch)Attribute.GetCustomAttribute(typeof(TCAMultiplayer.Patches.DebrisPhysicalizationPatch), typeof(HarmonyLib.HarmonyPatch));
            Require(target.Target == typeof(Falcon.Utilities.Debris) && target.Method == full.Name
                && target.Arguments.Select(t => t.FullName.Replace('+', '/')).SequenceEqual(signature),
                "Production patch no longer targets the verified six-argument helper");
            var code = full.Body.Instructions;
            var adds = code.Where(i => Calls(i, "UnityEngine.GameObject", "AddComponent")).ToArray();
            var bodyAdd = adds.Single(i => ((GenericInstanceMethod)i.Operand).GenericArguments[0].FullName == "UnityEngine.Rigidbody");
            var partAdd = adds.Single(i => ((GenericInstanceMethod)i.Operand).GenericArguments[0].FullName == "Falcon.Effects.DebrisPart");
            Require(bodyAdd.Offset == 0x20 && partAdd.Offset == 0x18a && full.Body.CodeSize == 425,
                "Native body/completion-marker IL shape changed");
            Require(!code.Any(i => Calls(i, "UnityEngine.GameObject", "GetComponent")), "Native helper now handles existing debris; review adapter");
            Require(code.Single(i => Calls(i, "UnityEngine.Transform", "SetParent")).Offset < bodyAdd.Offset,
                "Native detachment ordering changed");
            foreach (string setter in new[] { "set_velocity", "set_angularVelocity", "set_drag", "set_mass" })
                Require(code.Single(i => Calls(i, "UnityEngine.Rigidbody", setter)).Offset > bodyAdd.Offset
                    && code.Single(i => Calls(i, "UnityEngine.Rigidbody", setter)).Offset < partAdd.Offset,
                    "Completion marker precedes native physics initialization: " + setter);
            Require(adds.Count(i => i.Offset > bodyAdd.Offset && i.Offset < partAdd.Offset) == 2,
                "Native mesh/sphere collider setup changed");
            foreach (string effect in new[] { "AttachFireTrailEffect", "AttachSmokeTrailEffect", "AttachSmokeParticleEffect", "AttachRandomEffect" })
                Require(code.Single(i => Calls(i, "Falcon.Utilities.Debris", effect)).Offset < partAdd.Offset,
                    "Completion marker precedes native effect initialization");
            Require(code.Where(i => i.OpCode == OpCodes.Stfld && i.Offset > partAdd.Offset)
                .Select(i => ((FieldReference)i.Operand).Name).SequenceEqual(new[] { "TimeToLive", "Trail" }),
                "Native completion marker assignments changed");
            Require(methods.Single(m => m.Parameters.Count == 4).Body.Instructions
                .Count(i => Calls(i, "Falcon.Utilities.Debris", "SeparateAndPhysicalize")) == 1,
                "Four-argument helper no longer delegates to patched target");
            var wing = module.GetType("Falcon.Vehicles.WingDamage").Methods.Single(m => m.Name == "DestroyWing").Body.Instructions;
            Require(wing.First(i => Calls(i, "Falcon.Utilities.Debris", "SeparateAndPhysicalize")).Offset
                < wing.First(i => i.Operand is FieldReference && ((FieldReference)i.Operand).Name == "OnWingDestroyedAction").Offset,
                "Native wing callback no longer follows visual physicalization");
            var wheel = module.GetType("Falcon.Vehicles.FreeWheel").Methods.Single(m => m.Name == "DestroyWheel").Body.Instructions;
            Require(wheel.Count(i => Calls(i, "Falcon.Utilities.Debris", "SeparateAndPhysicalize")) == 3,
                "Native wheel collateral/wheel/gear physicalization changed");
            Console.WriteLine("Native metadata verified: 5DA3..., MVID 483b3962..., IL_0020 body, IL_018a completion; no native execution");
        }
    }
    public static int Main(string[] args)
    {
        var cases = new Dictionary<string, Action> {
            { "ExactNativeMetadataAndPatchTarget", () => NativeShape(args[0]) },
            { "Before_SharedF15MeshReproducesOneDuplicateBody", () => SharedF15Mesh(false) },
            { "After_SharedF15MeshPreservesFirstNativeInitialization", () => SharedF15Mesh(true) },
            { "BodyAloneDoesNotBypassNativeInitialization", () => IncompleteDebris("body-only") },
            { "MarkerAloneDoesNotBypassNativeInitialization", () => IncompleteDebris("marker-only") },
            { "AttachedObjectDoesNotBypassNativeInitialization", () => IncompleteDebris("attached") },
            { "OtherLayerDoesNotBypassNativeInitialization", () => IncompleteDebris("wrong-layer") },
            { "NullStillRunsNativeValidation", () => { UnityEngine.Rigidbody result; Require(RunPrefix(null, out result) && result == null, "Null input was hidden"); } },
            { "SeparateObjectsKeepIndependentNativePhysics", () => {
                var parent = new UnityEngine.Rigidbody { mass = 100, velocity = 10 };
                var first = Physicalize(new UnityEngine.GameObject(), parent, Falcon.Utilities.Debris.Effect.Fire, true);
                var second = Physicalize(new UnityEngine.GameObject(), parent, Falcon.Utilities.Debris.Effect.None, true);
                Require(!ReferenceEquals(first, second) && first.mass == 10 && second.mass == 10, "Debris objects shared state"); } }
        };
        int failures = 0;
        foreach (var item in cases)
            try { item.Value(); Console.WriteLine("PASS " + item.Key); }
            catch (Exception error) { failures++; Console.WriteLine("FAIL " + item.Key + ": " + error); }
        Console.WriteLine("RESULT " + (cases.Count - failures) + " passed; " + failures + " failed.");
        return failures == 0 ? 0 : 1;
    }
}
'@)

$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
if (!$sdk) { throw 'A local .NET SDK Roslyn compiler is required.' }
$references = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compilerArgs = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/target:exe', "/out:$fixtureRoot/DebrisFixture.exe")
foreach ($assembly in @('mscorlib', 'System', 'System.Core')) { $compilerArgs += "/reference:$references/$assembly.dll" }
$compilerArgs += @("/reference:$fixtureRoot/Mono.Cecil.dll")
$compilerArgs += @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | ForEach-Object { $_.FullName })
$evidence.Sources = @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | Get-FileHash -Algorithm SHA256 | Select-Object Path, Hash)
$evidence.Compiler = @(& $dotnet @compilerArgs 2>&1 | ForEach-Object { "$_" })
$compileExit = $LASTEXITCODE
$evidence.Compiler | Write-Output
if ($compileExit -ne 0) { throw "Isolated debris fixture compilation failed: $compileExit" }
# Compile just the prefix against real reference metadata as a separate disposable
# library too. This checks actual Harmony/native/Unity signatures; it neither runs
# their code nor builds TCAMP or any shared project output.
$nativeArgs = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/target:library', "/out:$fixtureRoot/NativeReferencePrefix.dll")
foreach ($assembly in @('mscorlib', 'System', 'System.Core')) { $nativeArgs += "/reference:$references/$assembly.dll" }
foreach ($assembly in @('0Harmony', 'Assembly-CSharp', 'UnityEngine.CoreModule', 'UnityEngine.PhysicsModule')) { $nativeArgs += "/reference:$repository/libs/$assembly.dll" }
$nativeArgs += "/reference:$references/Facades/netstandard.dll"
$nativeArgs += (Join-Path $fixtureRoot 'DebrisPhysicalizationPatch.cs')
$evidence.NativeReferenceCompiler = @(& $dotnet @nativeArgs 2>&1 | ForEach-Object { "$_" })
$nativeExit = $LASTEXITCODE
$evidence.NativeReferenceCompiler | Write-Output
if ($nativeExit -ne 0) { throw "Isolated prefix compilation against real native references failed: $nativeExit" }
$evidence.Results = @(& (Join-Path $fixtureRoot 'DebrisFixture.exe') (Join-Path $repository 'libs/Assembly-CSharp.dll') 2>&1 | ForEach-Object { "$_" })
$evidence.ExitCode = $LASTEXITCODE
$evidence.Results | Write-Output
if ($ReportPath) { [IO.File]::WriteAllText([IO.Path]::GetFullPath($ReportPath), ($evidence | ConvertTo-Json -Depth 8)) }
if ($evidence.ExitCode -ne 0) { throw "Isolated debris fixture failed: $($evidence.ExitCode)" }
