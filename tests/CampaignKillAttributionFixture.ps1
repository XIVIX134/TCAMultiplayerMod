[CmdletBinding()]
param([string]$SourceRoot, [switch]$Before)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$SourceRoot) { $SourceRoot = $repository }
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('TCAMP-CampaignCredit-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Path]::GetPathRoot($fixtureRoot) -ine 'C:\') { throw 'This managed fixture must run on C:.' }
New-Item -ItemType Directory -Path $fixtureRoot | Out-Null

# Execute the actual CampaignKillTracker, and the exact shared attribution
# methods extracted below, against deliberately bounded Unity/native doubles.
# No Unity runtime, Harmony hooks, physics, game copy or shared build is run.
Copy-Item -LiteralPath (Join-Path $SourceRoot 'src/Game/CampaignKillTracker.cs') -Destination $fixtureRoot
Copy-Item -LiteralPath (Join-Path $repository 'libs/Mono.Cecil.dll') -Destination $fixtureRoot
$damage = [IO.File]::ReadAllText((Join-Path $SourceRoot 'src/Sync/NativeWorldDamage.cs'))
$replication = [IO.File]::ReadAllText((Join-Path $SourceRoot 'src/Sync/NativeWorldReplication.cs'))
function Read-Method([string]$Text, [string]$Name) {
    $match = [regex]::Match($Text, '(?m)^        (?:private|internal) (?:ulong|bool) ' + $Name + '\([^\r\n]*\)\s*\{')
    if (!$match.Success) { return '' }
    $start = $match.Index; $cursor = $Text.IndexOf('{', $start); $depth = 1; $cursor++
    while ($depth -gt 0 -and $cursor -lt $Text.Length) {
        if ($Text[$cursor] -eq '{') { $depth++ }; if ($Text[$cursor] -eq '}') { $depth-- }; $cursor++
    }
    if ($depth -ne 0) { throw "Could not extract $Name" }
    return $Text.Substring($start, $cursor - $start)
}
$resolver = Read-Method $damage 'ResolveAttackerPeer'
$provider = Read-Method $damage 'ResolveCampaignAttackerPeer'
$identity = [regex]::Match($replication, '(?m)^        internal ulong ResolveTargetId\(Target target\) =>[^\r\n]+').Value
if (!$resolver -or !$identity) { throw 'Shared attribution methods not found.' }
if (!$Before -and !$provider) { throw 'The current attribution provider was not found.' }
if ($replication -notmatch '_targetIds\.Clear\(\)' -or $replication -notmatch '_actorOwners\.Clear\(\)') { throw 'Match reset no longer clears attribution.' }
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'SharedAttribution.cs'), @"
using System;
using System.Collections.Generic;
using Falcon.Targeting;
using TCAMultiplayer.Core;
namespace TCAMultiplayer.Sync {
internal sealed partial class NativeWorldReplication {
    private readonly Dictionary<Target, ulong> _targetIds = new Dictionary<Target, ulong>();
    private readonly Dictionary<ulong, ulong> _actorOwners = new Dictionary<ulong, ulong>();
    private readonly GameSession _session;
    internal WorldScope Scope; internal bool Active = true;
    internal NativeWorldReplication(GameSession session) { _session = session; Scope = new WorldScope(session.SessionId, session.MatchId); }
    internal void Bind(Target source, ulong actor, ulong peer) { _targetIds[source] = actor; _actorOwners[actor] = peer; }
    internal void ClearRetainedState() { _targetIds.Clear(); _actorOwners.Clear(); }
$resolver
$provider
$identity
}}
"@)
[IO.File]::WriteAllText((Join-Path $fixtureRoot 'Fixture.cs'), @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Falcon.Damage;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Sync;

namespace UnityEngine {
    public class Object {
        public bool NativeDestroyed;
        public static bool operator ==(Object a, Object b) {
            bool an = ReferenceEquals(a, null), bn = ReferenceEquals(b, null);
            if (an && bn) return true;
            if (an) return b.NativeDestroyed; if (bn) return a.NativeDestroyed;
            return ReferenceEquals(a, b);
        }
        public static bool operator !=(Object a, Object b) { return !(a == b); }
        public override bool Equals(object other) { return ReferenceEquals(this, other); }
        public override int GetHashCode() { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this); }
    }
    public class Component : Object {
        public static int DestroyedHierarchyCalls;
        public UniAircraft Aircraft; public Falcon.Vehicles.JVehicle2 Vehicle;
        public Damageable Primary; public Target ChildTarget;
        public GameObject gameObject;
        private void RequireNative() { if (NativeDestroyed) { DestroyedHierarchyCalls++; throw new InvalidOperationException("Destroyed Unity hierarchy access"); } }
        public T GetComponentInParent<T>() where T : class {
            RequireNative(); if (this is T) return this as T;
            if (typeof(T) == typeof(UniAircraft)) return Aircraft as T;
            if (typeof(T) == typeof(Falcon.Vehicles.JVehicle2)) return Vehicle as T;
            return null;
        }
        public T GetComponentInChildren<T>() where T : class { RequireNative(); return (typeof(T) == typeof(Target) ? (object)ChildTarget : Primary) as T; }
    }
    public class GameObject : Component { }
}
namespace Falcon.Targeting {
    public enum TargetType : byte { None, Fighter, Armor }
    public enum Coalition { Blue, Red }
    public class Target : UnityEngine.Component { public Coalition Coalition; public string DataName = "Target"; public TargetType TargetType = TargetType.Armor; }
}
namespace Falcon.Damage {
    public struct DamageSource { public Target SourceTarget; public string Weapon; public bool IsCausedByWeapon; }
    public struct DestroyedEvent { public Damageable Destroyed; public DamageSource DamageSource; }
    public class Damageable : UnityEngine.Component {
        public static event Action<DestroyedEvent> OnAnythingDestroyed;
        public static void Raise(DestroyedEvent value) { OnAnythingDestroyed?.Invoke(value); }
    }
}
namespace Falcon.UniversalAircraft { public class UniAircraft : UnityEngine.Component { public Damageable Damage; } }
namespace Falcon.Vehicles { public class JVehicle2 : UnityEngine.Component { public Damageable Damage; public Target Target; } }
namespace TCAMultiplayer.Core {
    public enum MultiplayerGameMode { CampaignPvE, Other }
    public class GameSession {
        public bool IsHost = true; public ulong LocalPeerId = 1, SessionId = 42; public uint MatchId = 7;
        public MultiplayerGameMode GameMode = MultiplayerGameMode.CampaignPvE;
        public readonly HashSet<ulong> Players = new HashSet<ulong> { 1, 2 };
        public object GetPlayer(ulong peer) { return Players.Contains(peer) ? this : null; }
    }
    public static class Log { public static void Info(string a, string b) {} public static void Debug(string a, string b) {} }
}
namespace TCAMultiplayer.Sync {
    internal struct WorldScope {
        public ulong Session; public uint Match; public bool IsValid { get { return Session != 0 && Match != 0; } }
        public WorldScope(ulong session, uint match) { Session = session; Match = match; }
        public bool Equals(WorldScope other) { return Session == other.Session && Match == other.Match; }
    }
    public class RemoteAircraftManager {
        public readonly Dictionary<ulong, UniAircraft> Aircraft = new Dictionary<ulong, UniAircraft>();
        public IEnumerable<ulong> GetAllPeerIds() { return Aircraft.Keys; }
        public UniAircraft GetAircraft(ulong peer) { return Aircraft.TryGetValue(peer, out var value) ? value : null; }
    }
}
namespace TCAMultiplayer.Game {
    public class CampaignEntityStateManager {
        public readonly Dictionary<object, uint> Entities = new Dictionary<object, uint>();
        public bool TryResolveEntityId(UniAircraft source, out uint id) { id = 0; return source != null && Entities.TryGetValue(source, out id); }
        public bool TryResolveEntityId(Falcon.Vehicles.JVehicle2 source, out uint id) { id = 0; return source != null && Entities.TryGetValue(source, out id); }
        public bool TryResolveEntityId(Target source, out uint id) { id = 0; return source != null && Entities.TryGetValue(source, out id); }
    }
    public class ScoreTracker {
        public int Calls; public ulong Killer;
        public bool RecordCampaignEntityKill(ulong peer, uint entity, string name, string weapon, byte target) { Calls++; Killer = peer; return true; }
    }
}
public static class Fixture {
    private static bool Before;
    private static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
    private sealed class Run : IDisposable {
        internal GameSession Session = new GameSession(); internal RemoteAircraftManager Remotes = new RemoteAircraftManager();
        internal CampaignEntityStateManager Entities = new CampaignEntityStateManager(); internal ScoreTracker Scores = new ScoreTracker();
        internal NativeWorldReplication World; internal CampaignKillTracker Tracker; internal UniAircraft Local;
        internal Target Source; internal Target Victim; internal Damageable Primary;
        internal Run(ulong peer = 2, bool canonical = true) {
            Source = new Target { Coalition = Coalition.Blue }; var aircraft = new UniAircraft { ChildTarget = Source }; Source.Aircraft = aircraft;
            if (peer == 1) Local = aircraft; else Remotes.Aircraft[peer] = aircraft;
            World = new NativeWorldReplication(Session); World.Bind(Source, 10, peer);
            var vehicle = new Falcon.Vehicles.JVehicle2(); Primary = new Damageable { Vehicle = vehicle };
            Victim = new Target { Coalition = Coalition.Red }; vehicle.Damage = Primary; vehicle.Target = Victim; Entities.Entities[vehicle] = 5;
            var provider = typeof(NativeWorldReplication).GetMethod("ResolveCampaignAttackerPeer", BindingFlags.Instance | BindingFlags.NonPublic);
            var ctor = typeof(CampaignKillTracker).GetConstructors().Single();
            var args = new List<object> { Session, Entities, Remotes, (Func<UniAircraft>)(() => Local), Scores };
            if (ctor.GetParameters().Length == 6) args.Add(canonical ? (Func<Target, ulong>)(target => (ulong)provider.Invoke(World, new object[] { target })) : null);
            Tracker = (CampaignKillTracker)ctor.Invoke(args.ToArray());
        }
        internal void Hit(Target source = null) { Damageable.Raise(new DestroyedEvent { Destroyed = Primary, DamageSource = new DamageSource { SourceTarget = source ?? Source, Weapon = "Gun", IsCausedByWeapon = true } }); }
        public void Dispose() { Tracker.Dispose(); }
    }
    private static void RetiredSource(ulong peer, bool destroyed) {
        using (var r = new Run(peer)) {
            var firedFrom = r.Source; // Native Bullet2.FiredFrom / DamageSource field is a held managed reference.
            r.Source.NativeDestroyed = destroyed;
            if (peer == 1) r.Local = new UniAircraft(); else r.Remotes.Aircraft[peer] = new UniAircraft();
            Require(ReferenceEquals(firedFrom, r.Source), "Held source unexpectedly changed");
            r.Hit(); Require(r.Scores.Calls == (Before ? 0 : 1), "Retired source lost campaign kill credit");
            if (!Before) Require(r.Scores.Killer == peer, "Credit changed to replacement aircraft/peer");
            Require(UnityEngine.Component.DestroyedHierarchyCalls == 0, "Fix touched destroyed native hierarchy");
        }
    }
    private static bool Calls(Instruction i, string type, string name) { var method = i.Operand as MethodReference; return method != null && method.DeclaringType.FullName == type && method.Name == name; }
    private static void NativeMetadata(string path) {
        using (var sha = SHA256.Create()) Require(BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", "") == "5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B", "Wrong native game hash");
        using (var asm = AssemblyDefinition.ReadAssembly(path)) {
            var module = asm.MainModule; var target = module.GetType("Falcon.Targeting.Target");
            var getter = target.Properties.Single(p => p.Name == "Coalition").GetMethod.Body.Instructions;
            Require(getter.Count == 3 && getter[1].OpCode == OpCodes.Ldfld && getter[2].OpCode == OpCodes.Ret, "Coalition is no longer a plain managed getter");
            var source = module.GetType("Falcon.Damage.DamageSource");
            Require(source.Fields.Any(f => f.Name == "SourceTarget") && source.Fields.Any(f => f.Name == "IsCausedByWeapon"), "Damage source fields changed");
            var bullet = module.GetType("Falcon.Weapons.Bullet2");
            foreach (var name in new[] { "HandleImpactDamage", "HandleExplosionDamage" }) {
                var il = bullet.Methods.Single(m => m.Name == name).Body.Instructions;
                Require(il.Any(i => i.OpCode == OpCodes.Ldfld && (i.Operand as FieldReference)?.Name == "FiredFrom") && il.Any(i => Calls(i, "Falcon.Damage.DamageSource", ".ctor")), "Native bullet no longer passes retained FiredFrom: " + name);
                Require(!il.Any(i => Calls(i, "UnityEngine.Object", "op_Equality")) || name == "HandleImpactDamage", "Unexpected source null normalization");
            }
            var final = module.GetType("Falcon.Damage.Damageable").Methods.Single(m => m.Name == "ApplyFinalDamage").Body.Instructions;
            var eventStore = final.Single(i => i.OpCode == OpCodes.Stfld && (i.Operand as FieldReference)?.FullName == "Falcon.Damage.DamageSource Falcon.Damage.DestroyedEvent::DamageSource");
            Require(eventStore.Previous.OpCode == OpCodes.Ldarg_1, "Destruction callback no longer retains exact damage source argument");
        }
    }
    public static int Main(string[] args) {
        Before = args.Length > 1 && args[1] == "before";
        var cases = new Dictionary<string, Action> {
            { "ExactNativeMetadata_NoRuntimeExecution", () => NativeMetadata(args[0]) },
            { "CurrentRemoteSource", () => { using (var r = new Run()) { r.Hit(); Require(r.Scores.Killer == 2 && r.Scores.Calls == 1, "Current remote lost credit"); } } },
            { "CurrentLocalSource", () => { using (var r = new Run(1)) { r.Hit(); Require(r.Scores.Killer == 1, "Current local lost credit"); } } },
            { "DestroyedRemoteSourceAfterRespawn", () => RetiredSource(2, true) },
            { "DestroyedLocalSourceAfterRespawn", () => RetiredSource(1, true) },
            { "OldLiveSourceAfterReplicaReplacement", () => RetiredSource(2, false) },
            { "FriendlyHeldSource", () => { using (var r = new Run()) { r.Source.NativeDestroyed = true; r.Victim.Coalition = Coalition.Blue; r.Hit(); Require(r.Scores.Calls == 0, "Friendly source credited"); } } },
            { "AiOrUnknownSource", () => { using (var r = new Run()) { r.World.Bind(r.Source, 10, 0); r.Entities.Entities[r.Source] = 12; r.Hit(); Require(r.Scores.Calls == 0, "AI source credited"); } } },
            { "NoSource", () => { using (var r = new Run()) { r.Source = null; r.Hit(); Require(r.Scores.Calls == 0, "Missing source credited"); } } },
            { "DuplicatePrimaryDestruction", () => { using (var r = new Run()) { r.Hit(); r.Hit(); Require(r.Scores.Calls == 1, "Duplicate kill credited"); r.Tracker.Reset(); r.Hit(); Require(r.Scores.Calls == 2, "Mission dedupe reset broken"); } } },
            { "ClientCannotCredit", () => { using (var r = new Run()) { r.Session.IsHost = false; r.Hit(); Require(r.Scores.Calls == 0, "Client credited"); } } },
            { "OtherGameModeCannotCredit", () => { using (var r = new Run()) { r.Session.GameMode = MultiplayerGameMode.Other; r.Hit(); Require(r.Scores.Calls == 0, "Non-campaign credited"); } } }
        };
        if (!Before) {
            cases.Add("CanonicalUnknownCannotFallBackToLiveAircraft", () => { using (var r = new Run()) { r.World.ClearRetainedState(); r.Hit(); Require(r.Scores.Calls == 0, "Unknown canonical source used live fallback"); } });
            cases.Add("OldMatchCannotCredit", () => { using (var r = new Run()) { r.Session.MatchId++; r.Hit(); Require(r.Scores.Calls == 0, "Old match credited"); } });
            cases.Add("OldSessionCannotCredit", () => { using (var r = new Run()) { r.Session.SessionId++; r.Hit(); Require(r.Scores.Calls == 0, "Old session credited"); } });
            cases.Add("InactiveWorldCannotCredit", () => { using (var r = new Run()) { r.World.Active = false; r.Hit(); Require(r.Scores.Calls == 0, "Inactive world credited"); } });
            cases.Add("RemovedPlayerCannotCredit", () => { using (var r = new Run()) { r.Session.Players.Remove(2); r.Hit(); Require(r.Scores.Calls == 0, "Removed player credited"); } });
            cases.Add("RetainedFriendlyLiveSource", () => { using (var r = new Run()) { r.Victim.Coalition = Coalition.Blue; r.Hit(); Require(r.Scores.Calls == 0, "Friendly live source credited"); } });
        }
        int failed = 0;
        foreach (var test in cases) try { test.Value(); Console.WriteLine("PASS " + test.Key); } catch (Exception error) { failed++; Console.WriteLine("FAIL " + test.Key + ": " + error); }
        Console.WriteLine((Before ? "BEFORE: reproduced zero credit for 3 retained-source cases. " : "AFTER: retained-source credit restored. ") + (cases.Count - failed) + " passed; " + failed + " failed. Managed boundary only; no native game launch.");
        return failed == 0 ? 0 : 1;
    }
}
'@)
$dotnet = (Get-Command dotnet -CommandType Application).Source
$sdk = Get-ChildItem -LiteralPath (Join-Path (Split-Path $dotnet) 'sdk') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Roslyn/bincore/csc.dll') } |
    Sort-Object { [version]($_.Name -split '-')[0] } -Descending | Select-Object -First 1
$references = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
$compilerArgs = @((Join-Path $sdk.FullName 'Roslyn/bincore/csc.dll'), '/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/target:exe', "/out:$fixtureRoot/Fixture.exe")
foreach ($assembly in @('mscorlib', 'System', 'System.Core')) { $compilerArgs += "/reference:$references/$assembly.dll" }
$compilerArgs += "/reference:$fixtureRoot/Mono.Cecil.dll"
$compilerArgs += @(Get-ChildItem -LiteralPath $fixtureRoot -Filter '*.cs' | ForEach-Object { $_.FullName })
& $dotnet @compilerArgs
if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed: $LASTEXITCODE" }
Write-Output "FixtureRoot=$fixtureRoot"
if ($Before) { & (Join-Path $fixtureRoot 'Fixture.exe') (Join-Path $repository 'libs/Assembly-CSharp.dll') before }
else { & (Join-Path $fixtureRoot 'Fixture.exe') (Join-Path $repository 'libs/Assembly-CSharp.dll') }
if ($LASTEXITCODE -ne 0) { throw "Campaign attribution fixture failed: $LASTEXITCODE" }
