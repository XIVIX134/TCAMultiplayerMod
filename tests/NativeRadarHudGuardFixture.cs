// Built only by NativeRadarHudGuardFixture.ps1. Real HarmonyX patches the
// exact extracted production attributes/wrappers against simulated native HUD
// entry points. Cecil reads the real engine metadata; no game method executes.
#if NATIVE_RADAR_HUD_GUARD_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Falcon.UniversalAircraft;
using Falcon.Targeting;
using TCAMultiplayer.Patches;

namespace UnityEngine
{
    // Only the Unity live/destroyed-object comparison boundary is simulated.
    public class Object
    {
        public bool Destroyed;
        public static bool operator ==(Object a, Object b) => ReferenceEquals(a, null)
            ? ReferenceEquals(b, null) || b.Destroyed : ReferenceEquals(b, null) ? a.Destroyed : ReferenceEquals(a, b);
        public static bool operator !=(Object a, Object b) => !(a == b);
        public override bool Equals(object other) => ReferenceEquals(this, other);
        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }
    public sealed class Camera : Object { }
    public struct Vector3 { public float z; }
}
namespace Falcon.Targeting
{
    public sealed class Target : UnityEngine.Object { public int Coalition = 2; public float Position = 17; }
    public sealed class Radar
    {
        public Target OwnTarget;
        public Target LockedTarget;
        public bool IsLocked => LockedTarget != null;
        public readonly List<Target> DetectedTargets = new List<Target>();
    }
}
namespace Falcon.Vehicles
{
    public sealed class FireControl : UnityEngine.Object
    {
        public object LastLaunchedMunition = new object();
        public WeaponBoundary ActiveWeapon = new WeaponBoundary();
        public bool IsNavMode, HasGun = true, MissileHudSupported = true;
        public WeaponBoundary GetActiveWeapon() => ActiveWeapon;
        public object GetSelectedLauncher() => ActiveWeapon;
    }
    public sealed class WeaponBoundary { public bool HasSeeker = true; }
    public sealed class LandingGearBoundary { public bool IsWeightOnWheels; }
}
namespace Falcon.UniversalAircraft
{
    public sealed class UniAircraft : UnityEngine.Object
    {
        public static UniAircraft Player;
        public Radar Radar;
        public Target Target;
        public Falcon.Vehicles.FireControl FireControl;
        public Falcon.Vehicles.LandingGearBoundary LandingGear = new Falcon.Vehicles.LandingGearBoundary();
        // Sentinels prove the guard neither repairs objects nor changes gameplay.
        public int Hp = 475, Ammo = 149, Life = 7, LoadoutEpoch = 3;
    }
}
internal sealed class WorldBoundary { internal bool Active = true; internal int Readiness = 19; }
internal sealed partial class PluginBoundary
{
    internal WorldBoundary _world = new WorldBoundary();
    internal bool LocalAircraftRepairPending;
    internal bool ReadPredicate() => CanDrawNativeRadarHud();
}
internal sealed class SentinelFault : Exception { }
internal static class NativeBoundary
{
    internal static readonly int[] Entries = new int[3];
    internal static readonly int[] Completions = new int[3];
    internal static int EmptyPlayerClears, UpdateEmptyPlayerClears, FixedEmptyPlayerSkips, HiddenHudReturns, Sink;
    internal static Exception Fault;
    internal static string FaultHelper;
    internal static Exception HelperFault;
    internal static readonly List<string> Helpers = new List<string>();
    internal static bool Paused, SupportedCamera, ViewOwnAircraft;
    internal static UnityEngine.Camera ActiveCamera;
    internal static UnityEngine.Vector3 ScreenForward;
    internal static void Reset()
    {
        Array.Clear(Entries, 0, 3); Array.Clear(Completions, 0, 3);
        EmptyPlayerClears = UpdateEmptyPlayerClears = FixedEmptyPlayerSkips = HiddenHudReturns = Sink = 0;
        Fault = HelperFault = null; FaultHelper = null; Helpers.Clear();
        Paused = SupportedCamera = ViewOwnAircraft = true;
        ActiveCamera = new UnityEngine.Camera(); ScreenForward = new UnityEngine.Vector3 { z = 1 };
    }
    internal static void Enter(int index) { Entries[index]++; if (Fault != null) throw Fault; }
    internal static void Helper(string name)
    {
        Helpers.Add(name);
        if (name == FaultHelper && HelperFault != null) throw HelperFault;
    }
}
namespace Falcon.Game2.UI.HUD
{
    public sealed class GameHUDRadar
    {
        // Original signature and first dangerous read: native-GameHUDRadar.cs:106.
        // Pool/rendering and iteration are deliberately not emulated.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void LateUpdate()
        {
            NativeBoundary.Enter(0);
            var ownship = UniAircraft.Player;
            if (ownship == null) { NativeBoundary.EmptyPlayerClears++; return; }
            NativeBoundary.Sink += ownship.Radar.DetectedTargets.Count;
            foreach (var detected in ownship.Radar.DetectedTargets)
                NativeBoundary.Sink += detected.Coalition == ownship.Target.Coalition ? 1 : 0;
            NativeBoundary.Completions[0]++;
        }
    }
    public sealed class GameHUD
    {
        // Native logical entry paths and helper ordering are preserved here.
        // Flight instruments, audio/rendering, camera math, pools and widget
        // state remain explicit boundaries, not copies of the complete engine.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void Update()
        {
            NativeBoundary.Enter(1);
            if (UniAircraft.Player == null) { NativeBoundary.UpdateEmptyPlayerClears++; return; }
            PlayInfraredSeekerAudio(NativeBoundary.SupportedCamera);
            if (!NativeBoundary.ViewOwnAircraft || !NativeBoundary.SupportedCamera)
            { NativeBoundary.HiddenHudReturns++; return; }
            NativeBoundary.Sink += UniAircraft.Player.FireControl.IsNavMode ? 1 : 0;
            if (NativeBoundary.Paused)
            {
                RunNavMarkerLogic(NativeBoundary.ActiveCamera);
                RunTargetBoxLogic(NativeBoundary.ActiveCamera);
                RunWeaponsSymbology(NativeBoundary.ActiveCamera, NativeBoundary.ScreenForward);
                RunGunPiperSymbology(NativeBoundary.ActiveCamera);
            }
            RunMunitionDLZ();
            NativeBoundary.Completions[1]++;
        }
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void FixedUpdate()
        {
            NativeBoundary.Enter(2);
            if (UniAircraft.Player == null) { NativeBoundary.FixedEmptyPlayerSkips++; return; }
            RunNavMarkerLogic(NativeBoundary.ActiveCamera);
            RunTargetBoxLogic(NativeBoundary.ActiveCamera);
            RunWeaponsSymbology(NativeBoundary.ActiveCamera, NativeBoundary.ScreenForward);
            RunGunPiperSymbology(NativeBoundary.ActiveCamera);
            NativeBoundary.Completions[2]++;
        }
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void PlayInfraredSeekerAudio(bool isOnHUDSupportedCamera)
        {
            NativeBoundary.Helper("PlayInfraredSeekerAudio");
            GC.KeepAlive(UniAircraft.Player.FireControl.GetSelectedLauncher());
        }
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void RunNavMarkerLogic(UnityEngine.Camera activeCamera)
        {
            NativeBoundary.Helper("RunNavMarkerLogic");
            if (activeCamera == null || (UniAircraft.Player != null && !UniAircraft.Player.FireControl.IsNavMode)) return;
        }
        // Native has this camera parameter, including its early return.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void RunTargetBoxLogic(UnityEngine.Camera activeCamera)
        {
            NativeBoundary.Helper("RunTargetBoxLogic");
            if (activeCamera == null) return;
            NativeBoundary.Sink += UniAircraft.Player.Radar.DetectedTargets.Count + 1;
            GC.KeepAlive(UniAircraft.Player.FireControl.GetActiveWeapon());
        }
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void RunWeaponsSymbology(UnityEngine.Camera activeCamera, UnityEngine.Vector3 screenPositionForward)
        {
            NativeBoundary.Helper("RunWeaponsSymbology");
            var weapon = UniAircraft.Player.FireControl.GetActiveWeapon();
            if (weapon == null || UniAircraft.Player.LandingGear.IsWeightOnWheels) return;
            if (weapon.HasSeeker) RunMissileSymbology(activeCamera, screenPositionForward);
            else RunBombSymbology(activeCamera, screenPositionForward);
        }
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void RunMissileSymbology(UnityEngine.Camera activeCamera, UnityEngine.Vector3 screenPositionForward)
        {
            NativeBoundary.Helper("RunMissileSymbology");
            if (screenPositionForward.z < 0) return;
            if (UniAircraft.Player.FireControl.MissileHudSupported)
                NativeBoundary.Sink += UniAircraft.Player.Radar.IsLocked ? 1 : 0;
        }
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void RunBombSymbology(UnityEngine.Camera activeCamera, UnityEngine.Vector3 screenPositionForward)
        {
            NativeBoundary.Helper("RunBombSymbology");
            if (screenPositionForward.z < 0) return;
            GC.KeepAlive(UniAircraft.Player.FireControl.GetSelectedLauncher());
        }
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void RunGunPiperSymbology(UnityEngine.Camera activeCamera)
        {
            NativeBoundary.Helper("RunGunPiperSymbology");
            var player = UniAircraft.Player;
            if (player.FireControl.IsNavMode || player.LandingGear.IsWeightOnWheels || !player.FireControl.HasGun) return;
            var locked = player.Radar.LockedTarget;
            if (locked != null) NativeBoundary.Sink += (int)player.Target.Position;
        }
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private void RunMunitionDLZ()
        {
            NativeBoundary.Helper("RunMunitionDLZ");
            var player = UniAircraft.Player;
            var locked = player.Radar.LockedTarget;
            if (locked == null && player.FireControl.LastLaunchedMunition == null) return;
            GC.KeepAlive(player.FireControl.GetActiveWeapon());
            if (locked != null) NativeBoundary.Sink += (int)player.Target.Position;
        }
    }
}
internal static class NativeRadarHudGuardFixture
{
    private const string Owner = "tcamp.tests.native-radar-hud-guard-r11";
    private static int _passed, _failed;
    private static readonly Type[] Types = { typeof(Falcon.Game2.UI.HUD.GameHUDRadar), typeof(Falcon.Game2.UI.HUD.GameHUD), typeof(Falcon.Game2.UI.HUD.GameHUD) };
    private static readonly string[] Names = { "LateUpdate", "Update", "FixedUpdate" };
    private static readonly MethodInfo[] Methods = Enumerable.Range(0, 3).Select(i => Types[i].GetMethod(Names[i], BindingFlags.Instance | BindingFlags.NonPublic)).ToArray();
    private static void Check(bool okay, string detail) { if (!okay) throw new Exception(detail); }
    private static void Case(string name, Action action)
    {
        try { action(); _passed++; Console.WriteLine("PASS " + name); }
        catch (Exception error) { _failed++; Console.WriteLine("FAIL " + name + ": " + error.GetType().Name + ": " + error.Message); }
    }
    private static PluginBoundary Healthy()
    {
        NativeBoundary.Reset();
        var target = new Target();
        var radar = new Radar { OwnTarget = target, LockedTarget = new Target() };
        radar.DetectedTargets.Add(new Target());
        UniAircraft.Player = new UniAircraft { Target = target, Radar = radar, FireControl = new Falcon.Vehicles.FireControl() };
        var plugin = new PluginBoundary(); plugin.WireProduction(); return plugin;
    }
    private static Exception Invoke(int index)
    {
        try
        {
            Methods[index].Invoke(Activator.CreateInstance(Types[index]), null);
            return null;
        }
        // Reflection wraps faults. This reports them to assertions; it does not
        // catch/filter any fault in the production guard or simulated native body.
        catch (TargetInvocationException error) { return error.InnerException; }
    }
    private static void Unchanged(PluginBoundary plugin, UniAircraft player, WorldBoundary world, Radar radar, Target target, Falcon.Vehicles.FireControl fire, bool pending)
    {
        Check(ReferenceEquals(UniAircraft.Player, player) && ReferenceEquals(plugin._world, world), "player/world identity mutated");
        Check(ReferenceEquals(player.Radar, radar) && ReferenceEquals(player.Target, target) && ReferenceEquals(player.FireControl, fire), "native helpers mutated");
        Check(player.Hp == 475 && player.Ammo == 149 && player.Life == 7 && player.LoadoutEpoch == 3 && world.Readiness == 19 && world.Active, "authoritative/readiness data mutated");
        Check(plugin.LocalAircraftRepairPending == pending, "repair pending mutated");
    }
    private static void Blocked(string scenario, Action<PluginBoundary> arrange)
    {
        for (var i = 0; i < 3; i++)
        {
            var index = i;
            Case("installed-guard/" + scenario + "/" + Names[index], () =>
            {
                var plugin = Healthy(); arrange(plugin);
                var player = UniAircraft.Player; var world = plugin._world; var radar = player.Radar; var target = player.Target; var fire = player.FireControl;
                var pending = plugin.LocalAircraftRepairPending;
                Check(!plugin.ReadPredicate(), "extracted readiness predicate unexpectedly true");
                var error = Invoke(index);
                Check(error == null, "native boundary leaked " + error?.GetType().Name + "; helper path=" + string.Join(" -> ", NativeBoundary.Helpers));
                Check(NativeBoundary.Entries[index] == 0, "Harmony did not skip native method");
                Check(NativeBoundary.Helpers.Count == 0, "a dangerous helper ran despite parent guard");
                Unchanged(plugin, player, world, radar, target, fire, pending);
            });
        }
    }
    private static IEnumerable<Instruction> Calls(MethodDefinition method, string name) =>
        method.Body.Instructions.Where(ins => ins.Operand is MethodReference called && called.Name == name);
    private static bool Reads(MethodDefinition method, string name) => method.Body.Instructions.Any(ins =>
        ins.Operand is MethodReference called && called.Name == "get_" + name || ins.Operand is FieldReference field && field.Name == name);
    private static readonly string[] HelperNames = { "PlayInfraredSeekerAudio", "RunNavMarkerLogic", "RunTargetBoxLogic",
        "RunWeaponsSymbology", "RunMissileSymbology", "RunBombSymbology", "RunGunPiperSymbology", "RunMunitionDLZ" };
    private static string[] HelperCalls(MethodDefinition method) => method.Body.Instructions
        .Where(ins => ins.Operand is MethodReference called && called.DeclaringType.FullName == "Falcon.Game2.UI.HUD.GameHUD" && HelperNames.Contains(called.Name))
        .Select(ins => ((MethodReference)ins.Operand).Name).ToArray();
    private static void VerifyEmptyPlayerPath(MethodDefinition method)
    {
        var firstBranch = method.Body.Instructions.First(ins => ins.OpCode.FlowControl == FlowControl.Cond_Branch);
        Check(firstBranch.OpCode == OpCodes.Brfalse_S || firstBranch.OpCode == OpCodes.Brfalse, "empty-player branch shape changed");
        Check(Calls(method, "get_Player").First().Offset < firstBranch.Offset && Calls(method, "op_Equality").First().Offset < firstBranch.Offset,
            "native player null comparison does not precede first branch");
        // With Player == null, the first brfalse falls through into cleanup.
        // Follow its unconditional branches to return; no native code executes.
        var cursor = firstBranch.Next;
        for (var remaining = 100; remaining > 0 && cursor != null; remaining--)
        {
            if (cursor.OpCode == OpCodes.Ret) return;
            Check(!(cursor.Operand is MethodReference called && HelperNames.Contains(called.Name)), "empty-player branch reaches dangerous helper");
            Check(cursor.OpCode.FlowControl != FlowControl.Cond_Branch, "unexpected conditional inside empty-player cleanup");
            cursor = cursor.OpCode.FlowControl == FlowControl.Branch ? (Instruction)cursor.Operand : cursor.Next;
        }
        throw new Exception("empty-player cleanup does not reach return");
    }
    private static void NativeMetadata(string path)
    {
        using (var module = ModuleDefinition.ReadModule(path))
        {
            Case("native-5DA3-metadata/null-comparison-boundaries", () =>
            {
                Check(module.GetType("Falcon.Targeting.Radar").BaseType.FullName == "System.Object", "Radar must use ordinary reference null semantics");
                foreach (var type in new[] { "Falcon.Targeting.Target", "Falcon.Vehicles.FireControl", "Falcon.UniversalAircraft.UniAircraft" })
                    Check(module.GetType(type).BaseType.FullName == "UnityEngine.MonoBehaviour", type + " no longer uses Unity object lifetime semantics");
            });
            for (var i = 0; i < 3; i++)
            {
                var index = i;
                Case("native-5DA3-metadata/" + Names[index], () =>
                {
                    var type = module.GetType(Types[index].FullName);
                    var methods = type.Methods.Where(m => m.Name == Names[index]).ToArray();
                    Check(methods.Length == 1, "native overload count changed");
                    var method = methods[0];
                    Check(method.IsPrivate && !method.IsStatic && method.ReturnType.FullName == "System.Void" && !method.HasGenericParameters, "native private instance void shape changed");
                    var parameters = method.Parameters.Select(p => p.ParameterType.FullName).ToArray();
                    Check(parameters.Length == 0, "native parent must be parameterless");
                    Check(method.HasBody, "native parent body absent");
                    if (index == 0) Check(Reads(method, "Radar"), "native radar display read absent");
                    Console.WriteLine("META " + method.FullName + " token=" + method.MetadataToken + " ilBytes=" + method.Body.CodeSize);
                });
            }
            var hud = module.GetType("Falcon.Game2.UI.HUD.GameHUD");
            var update = hud.Methods.Single(m => m.Name == "Update");
            var fixedUpdate = hud.Methods.Single(m => m.Name == "FixedUpdate");
            foreach (var helperName in HelperNames)
            {
                var name = helperName;
                Case("native-5DA3-helper-shape/" + name, () =>
                {
                    var method = hud.Methods.Single(m => m.Name == name);
                    var args = name == "PlayInfraredSeekerAudio" ? new[] { "System.Boolean" }
                        : name == "RunMunitionDLZ" ? new string[0]
                        : name == "RunWeaponsSymbology" || name == "RunMissileSymbology" || name == "RunBombSymbology"
                            ? new[] { "UnityEngine.Camera", "UnityEngine.Vector3" } : new[] { "UnityEngine.Camera" };
                    Check(method.IsPrivate && !method.IsStatic && method.ReturnType.FullName == "System.Void"
                        && method.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(args), "native helper signature changed");
                    Check(Reads(method, "FireControl"), "native helper FireControl dependency absent");
                    if (name == "RunTargetBoxLogic" || name == "RunMissileSymbology" || name == "RunGunPiperSymbology" || name == "RunMunitionDLZ")
                        Check(Reads(method, "Radar"), "native helper Radar dependency absent");
                });
            }
            Case("native-5DA3-logical-path/Update", () =>
            {
                var calls = HelperCalls(update);
                Check(calls.SequenceEqual(new[] { "PlayInfraredSeekerAudio", "RunNavMarkerLogic", "RunTargetBoxLogic", "RunWeaponsSymbology", "RunGunPiperSymbology", "RunMunitionDLZ" }), "native Update helper order changed");
                Console.WriteLine("EDGE Update -> " + string.Join(" -> ", calls));
            });
            Case("native-5DA3-logical-path/FixedUpdate", () =>
            {
                var calls = HelperCalls(fixedUpdate);
                Check(calls.SequenceEqual(new[] { "RunNavMarkerLogic", "RunTargetBoxLogic", "RunWeaponsSymbology", "RunGunPiperSymbology" }), "native FixedUpdate helper order changed");
                Console.WriteLine("EDGE FixedUpdate -> " + string.Join(" -> ", calls));
            });
            Case("native-5DA3-logical-path/Update-pause-branch", () =>
            {
                var pause = Calls(update, "get_IsPaused").Single();
                var branch = update.Body.Instructions.First(ins => ins.Offset > pause.Offset && ins.OpCode.FlowControl == FlowControl.Cond_Branch);
                var target = (Instruction)branch.Operand;
                Check((branch.OpCode == OpCodes.Brfalse_S || branch.OpCode == OpCodes.Brfalse)
                    && branch.Offset < Calls(update, "RunNavMarkerLogic").Single().Offset
                    && target.Offset > Calls(update, "RunGunPiperSymbology").Single().Offset
                    && target.Offset <= Calls(update, "RunMunitionDLZ").Single().Offset, "unpaused branch must skip paused helper block but reach DLZ");
            });
            Case("native-5DA3-logical-path/Update-empty-player", () => VerifyEmptyPlayerPath(update));
            Case("native-5DA3-logical-path/FixedUpdate-empty-player", () => VerifyEmptyPlayerPath(fixedUpdate));
            Case("native-5DA3-logical-path/weapons-dispatch", () =>
            {
                var weapons = hud.Methods.Single(m => m.Name == "RunWeaponsSymbology");
                Check(HelperCalls(weapons).SequenceEqual(new[] { "RunMissileSymbology", "RunBombSymbology" })
                    && Reads(weapons, "IsWeightOnWheels") && Reads(weapons, "HasSeeker"), "native airborne seeker/bomb branches changed");
            });
            Case("native-5DA3-logical-path/gun-nonNAV-airborne-branch", () =>
            {
                var gun = hud.Methods.Single(m => m.Name == "RunGunPiperSymbology");
                var radar = gun.Body.Instructions.First(ins => ins.Operand is FieldReference field && field.Name == "Radar"
                    || ins.Operand is MethodReference called && called.Name == "get_Radar");
                Check(new[] { "get_IsNavMode", "get_IsWeightOnWheels", "get_HasGun" }.All(name => Calls(gun, name).First().Offset < radar.Offset), "native gun preconditions changed");
                Check(gun.Body.Instructions.Any(ins => ins.Offset < radar.Offset && ins.OpCode.FlowControl == FlowControl.Cond_Branch), "native gun early branch absent");
            });
        }
    }
    private static void FullParentPaths()
    {
        foreach (var selection in new[] { "missile", "bomb", "NAV" })
        foreach (var flow in new[] { "Update-paused", "Update-unpaused", "FixedUpdate" })
        {
            var mode = selection; var path = flow;
            Case("healthy-complete-parent-path/" + path + "/" + mode, () =>
            {
                var plugin = Healthy();
                var fire = UniAircraft.Player.FireControl;
                fire.IsNavMode = mode == "NAV";
                if (mode == "NAV") fire.ActiveWeapon = null;
                else fire.ActiveWeapon.HasSeeker = mode == "missile";
                NativeBoundary.Paused = path == "Update-paused";
                var index = path == "FixedUpdate" ? 2 : 1;
                var expected = new List<string>();
                if (index == 1) expected.Add("PlayInfraredSeekerAudio");
                if (index == 2 || NativeBoundary.Paused)
                {
                    expected.AddRange(new[] { "RunNavMarkerLogic", "RunTargetBoxLogic", "RunWeaponsSymbology" });
                    if (mode != "NAV") expected.Add(mode == "missile" ? "RunMissileSymbology" : "RunBombSymbology");
                    expected.Add("RunGunPiperSymbology");
                }
                if (index == 1) expected.Add("RunMunitionDLZ");
                var player = UniAircraft.Player;
                Check(Invoke(index) == null && NativeBoundary.Completions[index] == 1, "healthy parent did not complete");
                Check(NativeBoundary.Helpers.SequenceEqual(expected), "helper order differs: " + string.Join(" -> ", NativeBoundary.Helpers));
                Unchanged(plugin, player, plugin._world, player.Radar, player.Target, fire, false);
            });
        }
        for (var i = 1; i <= 2; i++)
        foreach (var missileMode in new[] { true, false })
        {
            var index = i; var missile = missileMode;
            Case("parent-protects-sibling/missing-radar-nonNAV-" + (missile ? "missile" : "gun") + "/" + Names[index], () =>
            {
                Healthy(); UniAircraft.Player.Radar = null;
                UniAircraft.Player.FireControl.IsNavMode = false;
                UniAircraft.Player.FireControl.ActiveWeapon.HasSeeker = missile;
                var error = Invoke(index);
                Console.WriteLine("OBS " + Names[index] + " missingRadar nonNAV " + (missile ? "missile" : "gun")
                    + " fault=" + (error?.GetType().Name ?? "none") + " entries=" + NativeBoundary.Entries[index] + " helpers=" + string.Join(" -> ", NativeBoundary.Helpers));
                Check(error == null && NativeBoundary.Entries[index] == 0 && NativeBoundary.Helpers.Count == 0, "unprotected sibling path: " + string.Join(" -> ", NativeBoundary.Helpers));
            });
        }
        Case("parent-protects-sibling/missing-FireControl-before-camera-visibility", () =>
        {
            Healthy(); UniAircraft.Player.FireControl = null; NativeBoundary.SupportedCamera = false;
            var error = Invoke(1);
            Console.WriteLine("OBS Update missingFireControl hiddenHUD fault=" + (error?.GetType().Name ?? "none") + " helpers=" + string.Join(" -> ", NativeBoundary.Helpers));
            Check(error == null && NativeBoundary.Entries[1] == 0 && NativeBoundary.Helpers.Count == 0, "unprotected seeker-audio FireControl read");
        });
        foreach (var helperName in new[] { "PlayInfraredSeekerAudio", "RunMissileSymbology", "RunGunPiperSymbology" })
        {
            var helper = helperName;
            Case("healthy-parent-propagates-helper-NRE/" + helper, () =>
            {
                Healthy(); var fault = new NullReferenceException("unrelated healthy helper UI reference");
                NativeBoundary.FaultHelper = helper; NativeBoundary.HelperFault = fault;
                Check(ReferenceEquals(Invoke(1), fault) && NativeBoundary.Completions[1] == 0 && NativeBoundary.Helpers.Last() == helper, "healthy helper fault swallowed or path changed");
            });
        }
    }
    public static int Main(string[] args)
    {
        NativeMetadata(args[0]);
        // Reproduce all three failures with no installed Harmony guard.
        for (var i = 0; i < 3; i++)
        {
            var index = i;
            Case("unguarded-missing-radar-reproduction/" + Names[index], () =>
            {
                Healthy(); UniAircraft.Player.Radar = null;
                Check(Invoke(index) is NullReferenceException && NativeBoundary.Entries[index] == 1, "unguarded null Radar did not reproduce NRE");
            });
        }
        var harmony = new Harmony(Owner);
        Case("Harmony-real-class-processor", () => harmony.CreateClassProcessor(typeof(WorldCombatPatch)).Patch());
        for (var i = 0; i < 3; i++)
        {
            var index = i;
            Case("Harmony-exact-target-installed/" + Names[index], () =>
            {
                var info = Harmony.GetPatchInfo(Methods[index]);
                var own = info?.Prefixes.Where(p => p.owner == Owner).ToArray();
                Console.WriteLine("PATCH " + Names[index] + " prefixes=" + (own?.Length ?? 0) + " methods=" + string.Join(",", own?.Select(p => p.PatchMethod.Name) ?? Enumerable.Empty<string>()));
                Check(own?.Length == 1, "expected exactly one actual installed prefix");
                Check(info.Postfixes.Count == 0 && info.Finalizers.Count == 0 && info.Transpilers.Count == 0, "unexpected fault-swallowing/rewrite hook");
            });
        }
        Case("Harmony-only-three-targets", () => Check(Harmony.GetAllPatchedMethods().Count(m => Harmony.GetPatchInfo(m).Owners.Contains(Owner)) == 3, "wrong installed target count"));
        FullParentPaths();
        Blocked("pending-repair", p => p.LocalAircraftRepairPending = true);
        Blocked("pending-repair-plus-missing-radar", p => { p.LocalAircraftRepairPending = true; UniAircraft.Player.Radar = null; });
        Blocked("missing-radar", p => UniAircraft.Player.Radar = null);
        Blocked("foreign-radar-owner", p => UniAircraft.Player.Radar.OwnTarget = new Target());
        Blocked("missing-radar-owner", p => UniAircraft.Player.Radar.OwnTarget = null);
        Blocked("missing-target", p => UniAircraft.Player.Target = null);
        Blocked("destroyed-target", p => UniAircraft.Player.Target.Destroyed = true);
        Blocked("missing-fire-control", p => UniAircraft.Player.FireControl = null);
        for (var i = 0; i < 3; i++)
        {
            var index = i;
            Case("healthy-native-runs/" + Names[index], () =>
            {
                var plugin = Healthy(); Check(plugin.ReadPredicate(), "healthy predicate false");
                Check(Invoke(index) == null && NativeBoundary.Completions[index] == 1, "healthy native method not completed");
            });
            foreach (var enabled in new[] { false, true })
            {
                var active = enabled;
                Case("unrelated-fault-propagates/world-" + active + "/" + Names[index], () =>
                {
                    var plugin = Healthy(); plugin._world.Active = active;
                    var fault = new SentinelFault(); NativeBoundary.Fault = fault;
                    Check(ReferenceEquals(Invoke(index), fault), "unrelated native exception swallowed or replaced");
                });
            }
            Case("delegate-null-preserves-native/" + Names[index], () =>
            {
                Healthy(); WorldCombatPatch.RadarHudReady = null; UniAircraft.Player.Radar = null;
                Check(Invoke(index) is NullReferenceException, "null delegate changed native behavior");
            });
            Case("unrelated-native-null-reference-propagates/" + Names[index], () =>
            {
                Healthy(); var fault = new NullReferenceException("unrelated UI reference"); NativeBoundary.Fault = fault;
                Check(ReferenceEquals(Invoke(index), fault), "unrelated native NullReferenceException swallowed or replaced");
            });
            Case("delegate-false-skips/" + Names[index], () =>
            {
                Healthy(); WorldCombatPatch.RadarHudReady = () => false;
                Check(Invoke(index) == null && NativeBoundary.Entries[index] == 0, "false delegate did not skip");
            });
            Case("delegate-true-runs/" + Names[index], () =>
            {
                Healthy(); WorldCombatPatch.RadarHudReady = () => true;
                Check(Invoke(index) == null && NativeBoundary.Completions[index] == 1, "true delegate did not run");
            });
            Case("delegate-exception-propagates/" + Names[index], () =>
            {
                Healthy(); var fault = new SentinelFault(); WorldCombatPatch.RadarHudReady = () => throw fault;
                Check(ReferenceEquals(Invoke(index), fault) && NativeBoundary.Entries[index] == 0, "delegate exception swallowed or native executed");
            });
            Case("delegate-null-reference-propagates/" + Names[index], () =>
            {
                Healthy(); var fault = new NullReferenceException("unexpected callback fault"); WorldCombatPatch.RadarHudReady = () => throw fault;
                Check(ReferenceEquals(Invoke(index), fault) && NativeBoundary.Entries[index] == 0, "delegate NullReferenceException swallowed or native executed");
            });
            Case("disabled-world-native-preserved/" + Names[index], () =>
            {
                var plugin = Healthy(); plugin._world.Active = false; plugin.LocalAircraftRepairPending = true; UniAircraft.Player.Radar = null;
                Check(plugin.ReadPredicate() && Invoke(index) is NullReferenceException, "disabled world unexpectedly guarded");
            });
            Case("absent-world-native-preserved/" + Names[index], () =>
            {
                var plugin = Healthy(); plugin._world = null; plugin.LocalAircraftRepairPending = true; UniAircraft.Player.Radar = null;
                Check(plugin.ReadPredicate() && Invoke(index) is NullReferenceException, "absent world unexpectedly guarded");
            });
            Case("repair-completion-resumes/" + Names[index], () =>
            {
                var plugin = Healthy(); plugin.LocalAircraftRepairPending = true; var saved = UniAircraft.Player.Radar; UniAircraft.Player.Radar = null;
                Check(Invoke(index) == null && NativeBoundary.Entries[index] == 0, "pending repair executed native");
                UniAircraft.Player.Radar = saved; plugin.LocalAircraftRepairPending = false;
                Check(Invoke(index) == null && NativeBoundary.Completions[index] == 1, "completed repair did not resume");
            });
            Case("teardown-clears-callback/" + Names[index], () =>
            {
                var old = Healthy(); Check(ReferenceEquals(WorldCombatPatch.RadarHudReady.Target, old), "production initialization did not bind this context");
                old.LocalAircraftRepairPending = true; old.DisposeProductionWiring();
                Check(WorldCombatPatch.RadarHudReady == null, "production teardown did not clear callback");
                Check(Invoke(index) == null && NativeBoundary.Completions[index] == 1, "old context still suppresses HUD");
                var next = new PluginBoundary(); next.WireProduction();
                Check(ReferenceEquals(WorldCombatPatch.RadarHudReady.Target, next) && Invoke(index) == null && NativeBoundary.Completions[index] == 2, "new context not installed");
            });
        }
        foreach (var destroyed in new[] { false, true })
        {
            var dead = destroyed;
            Case("empty-player-native-clearing/destroyed-" + dead, () =>
            {
                var plugin = Healthy(); if (dead) UniAircraft.Player.Destroyed = true; else UniAircraft.Player = null;
                Check(plugin.ReadPredicate(), "empty player incorrectly blocked");
                Check(Invoke(0) == null && NativeBoundary.EmptyPlayerClears == 1, "native radar empty-player clearing not retained");
                Check(Invoke(1) == null && Invoke(2) == null && NativeBoundary.UpdateEmptyPlayerClears == 1
                    && NativeBoundary.FixedEmptyPlayerSkips == 1 && NativeBoundary.Helpers.Count == 0, "empty-player parent clearing/skip changed");
                plugin.LocalAircraftRepairPending = true;
                Check(!plugin.ReadPredicate(), "pending repair must take precedence over empty player");
                for (var i = 0; i < 3; i++) Check(Invoke(i) == null && NativeBoundary.Entries[i] == 1, "pending repair executed an empty-player parent");
            });
        }
        Case("healthy-hidden-HUD-preserves-audio-before-early-return", () =>
        {
            Healthy(); NativeBoundary.SupportedCamera = false;
            Check(Invoke(1) == null && NativeBoundary.HiddenHudReturns == 1 && NativeBoundary.Completions[1] == 0
                && NativeBoundary.Helpers.SequenceEqual(new[] { "PlayInfraredSeekerAudio" }), "native hidden-HUD path changed");
        });
        harmony.UnpatchSelf();
        Console.WriteLine("TOTAL passed=" + _passed + " failed=" + _failed);
        return _failed == 0 ? 0 : 1;
    }
}
#endif
