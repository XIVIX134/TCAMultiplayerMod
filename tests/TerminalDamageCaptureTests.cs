// Run through TerminalDamageCaptureFixture.ps1. This isolated assembly compiles
// the entire production NativeWorldDamage.cs with bounded native doubles; it
// must not replace Unity types in the ordinary NUnit/native test assemblies.
#if TERMINAL_DAMAGE_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using Falcon.Damage;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;

namespace UnityEngine
{
    public class Object
    {
        public bool NativeDestroyed;
        public static bool operator ==(Object a, Object b)
        {
            if (ReferenceEquals(a, null)) return ReferenceEquals(b, null) || b.NativeDestroyed;
            if (ReferenceEquals(b, null)) return a.NativeDestroyed;
            return ReferenceEquals(a, b);
        }
        public static bool operator !=(Object a, Object b) => !(a == b);
        public override bool Equals(object other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }
    public class Component : Object
    {
        public static int DestroyedHierarchyCalls;
        public string name = "fixture";
        public UniAircraft Aircraft;
        public Damageable[] Children = Array.Empty<Damageable>();
        public WingDamage Wing;
        public readonly Transform CachedTransform = new Transform();
        public Transform transform { get { Check(); return CachedTransform; } }
        protected void Check()
        { if (NativeDestroyed) { DestroyedHierarchyCalls++; throw new InvalidOperationException("Destroyed hierarchy accessed"); } }
        public T GetComponentInParent<T>() where T : class { Check(); return Aircraft as T; }
        public T GetComponent<T>() where T : class { Check(); return Wing as T; }
        public T[] GetComponents<T>() where T : class { Check(); return this is T value ? new[] { value } : Array.Empty<T>(); }
        public T[] GetComponentsInChildren<T>(bool inactive) where T : class { Check(); return Children.Cast<T>().ToArray(); }
    }
    public class Transform
    {
        public string name = "part"; public Transform parent; public Vector3 position; public Quaternion rotation;
        public int GetSiblingIndex() => 0;
        public bool IsChildOf(Transform value) => ReferenceEquals(this, value) || (parent?.IsChildOf(value) ?? false);
    }
    public struct Vector3 { public float x, y, z; public Vector3(float a, float b, float c) { x = a; y = b; z = c; } }
    public struct Quaternion { public float x, y, z, w; public Quaternion(float a, float b, float c, float d) { x = a; y = b; z = c; w = d; } }
    public class Rigidbody { public Vector3 velocity; }
    public static class Time { public static int frameCount = 10; }
}
namespace Falcon.Targeting { public class Target : Component { } }
namespace Falcon.Damage
{
    public struct DamageSource
    {
        public int Damage; public Target SourceTarget; public string Weapon; public bool IsCausedByWeapon;
        public DamageSource(int amount, int penetration, int a, int b, Target target, object unused, Vector3 position, bool weapon, string name)
        { Damage = amount; SourceTarget = target; Weapon = name; IsCausedByWeapon = weapon; }
    }
    public struct DestroyedEvent { public Damageable Destroyed; public DamageSource DamageSource; }
    public class Damageable : Component
    {
        public int HitPoints = 100, MaxHitpoints = 100, Impacts;
        public bool IsDestroyed, IsInvincible;
        public float DifficultyMultiplier = 1;
        public DamageSource MostRecentDamage;
        public Damageable MirrorTarget;
        public void ApplyDamageFromImpact(DamageSource source)
        {
            Impacts++;
            if (IsDestroyed || IsInvincible || DifficultyMultiplier <= 0) return;
            HitPoints -= (int)(source.Damage * DifficultyMultiplier);
            if (!ReferenceEquals(MirrorTarget, null)) MirrorTarget.ApplyDamageFromImpact(source);
            if (source.IsCausedByWeapon) MostRecentDamage = source;
            if (HitPoints <= 0)
            {
                IsDestroyed = true;
                if (!ReferenceEquals(Aircraft, null) && ReferenceEquals(Aircraft.Damage, this)) Aircraft.DestroyAircraft();
            }
        }
    }
}
namespace Falcon.UniversalAircraft
{
    public class UniAircraft : Component
    {
        public enum DestructionReason { Air, GroundSoft, GroundHard, Water }
        private DestructionReason destroyedBy;
        public DestructionReason DestroyedBy => destroyedBy;
        public void SetFixtureReason(byte reason) => destroyedBy = (DestructionReason)reason;
        public Damageable Damage; public bool enabled, IsCriticallyDamaged;
        public int DestroyRequests, Ejections;
        public DestructionReason LastExplosionReason;
        // Native DestroyAircraft has no duplicate guard and does not set the
        // primary flag. Object.Destroy is deferred: keep this instance present.
        public void DestroyAircraft() { DestroyRequests++; LastExplosionReason = DestroyedBy; }
        public Rigidbody Rigidbody = new Rigidbody();
        public Falcon.Targeting.Target Target;
        private void DestroyPartsAtRandom(float delta) { }
    }
}
namespace Falcon.Vehicles
{
    public class JVehicle2 : Component { }
    public class WingDamage : Component
    {
        public void DestroyWing() { CachedTransform.parent = null; NativeDestroyed = true; }
    }
}
namespace HarmonyLib
{
    public static class AccessTools
    {
        public static System.Reflection.MethodInfo Method(Type type, string name)
            => type.GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        public static System.Reflection.FieldInfo Field(Type type, string name)
            => type.GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    }
}
namespace TCAMultiplayer.Patches
{
    public static class DamagePatch { public static int NetworkDamageDepth; }
    // No remote-player contact is in progress in these scenarios.
    public static class WorldCombatPatch { internal static bool InRemoteContact => false; }
}
namespace TCAMultiplayer.Core
{
    public static class Log
    {
        public static bool DebugEnabled => false;
        public static void Warning(string tag, string message) { }
        public static void Debug(string tag, string message) { }
    }
    public enum GameState { InGame, Spawning, Respawning }
    public class StateMachine { public GameState CurrentState = GameState.InGame; }
    public class Player
    {
        public uint LifeId = 7, LoadoutEpoch = 1;
        public bool IsAlive = true, IsAwaitingRespawn, IsConnected = true, IsJoiningMission;
    }
    public class GameSession
    {
        public bool IsHost; public ulong SessionId = 42, LocalPeerId; public uint MatchId = 9;
        public readonly StateMachine StateMachine = new StateMachine();
        public readonly Dictionary<ulong, Player> Players = new Dictionary<ulong, Player> { [1] = new Player(), [2] = new Player() };
        public Player GetPlayer(ulong id) => Players.TryGetValue(id, out var value) ? value : null;
        public Player GetLocalPlayer() => GetPlayer(LocalPeerId);
        public void EndPlayerLife(ulong peer) { GetPlayer(peer).IsAlive = false; GetPlayer(peer).IsAwaitingRespawn = true; }
        public bool ShouldSuppressFriendlyPlayerDamage(ulong attacker, ulong victim) => false;
    }
    public sealed class Router
    {
        private readonly Dictionary<PacketType, Action<ulong, byte[]>> _handlers = new Dictionary<PacketType, Action<ulong, byte[]>>();
        public void Register(PacketType type, Action<ulong, byte[]> action) => _handlers[type] = action;
        public void Unregister(PacketType type, Action<ulong, byte[]> action) => _handlers.Remove(type);
        public void Receive(ulong from, byte[] frame) { if (_handlers.TryGetValue((PacketType)frame[0], out var action)) action(from, frame); }
    }
    public class ConnectionManager
    {
        public readonly Router Router = new Router(); public event Action<ulong> OnPeerLeft { add { } remove { } }
        public readonly List<ulong> ConnectedPeers = new List<ulong> { 2 };
        public readonly List<(ulong Peer, byte[] Data, bool Reliable)> Sent = new List<(ulong, byte[], bool)>();
        public void SendReliable(ulong peer, byte[] frame) => Sent.Add((peer, frame, true));
        public void SendUnreliable(ulong peer, byte[] frame) => Sent.Add((peer, frame, false));
        public void BroadcastReliable(byte[] frame) { foreach (var peer in ConnectedPeers) SendReliable(peer, frame); }
    }
}
namespace TCAMultiplayer.Protocol
{
    public class DeathReportPacket
    {
        public ulong VictimId, KillerId; public uint LifeId; public string WeaponName, Reason;
        public static bool IsEjectionReason(string reason) => reason == "ejected";
    }
    public class AircraftDestructionVfxPacket
    {
        public const byte ReasonPilotsEjected = 4, ReasonCriticalBurning = 5;
        public ulong SessionId, VictimId; public uint MatchId, LifeId;
        public double PosX, PosY, PosZ; public float RotX, RotY, RotZ, RotW, VelX, VelY, VelZ;
        public byte DestructionReason;
    }
    public struct AircraftMotion
    {
        public ulong PlayerId; public double PosX, PosY, PosZ; public float RotX, RotY, RotZ, RotW, VelX, VelY, VelZ;
    }
    // Actor/session projection is a boundary double; world/damage serialization
    // and network delivery below use the real production implementations.
    internal class WorldActorState
    {
        internal AircraftMotion Motion; internal bool Alive;
        internal byte[] Serialize() { var w = PacketWriter.Acquire(); w.Write(Motion.PlayerId); w.Write(Alive); return w.ToArray(); }
        internal static WorldActorState Deserialize(byte[] bytes)
        {
            var r = PacketReader.Acquire(bytes);
            try { return new WorldActorState { Motion = new AircraftMotion { PlayerId = r.ReadUInt64() }, Alive = r.ReadBoolean() }; }
            finally { r.Release(); }
        }
    }
    public class CampaignEntity { public uint EntityId; public bool IsAlive; }
    public static class PacketSerializer
    {
        public static CampaignEntity DeserializeCampaignEntityState(byte[] bytes) => new CampaignEntity();
        public static byte[] SerializeAircraftDestructionVfx(AircraftDestructionVfxPacket p)
        {
            var w = PacketWriter.Acquire(); w.Write(p.SessionId); w.Write(p.MatchId); w.Write(p.LifeId); w.Write(p.VictimId);
            w.Write(p.PosX); w.Write(p.PosY); w.Write(p.PosZ); w.Write(p.RotX); w.Write(p.RotY); w.Write(p.RotZ); w.Write(p.RotW);
            w.Write(p.DestructionReason); w.Write(p.VelX); w.Write(p.VelY); w.Write(p.VelZ); return w.ToArray();
        }
        public static AircraftDestructionVfxPacket DeserializeAircraftDestructionVfx(byte[] bytes)
        {
            var r = PacketReader.Acquire(bytes);
            try { return new AircraftDestructionVfxPacket { SessionId = r.ReadUInt64(), MatchId = r.ReadUInt32(), LifeId = r.ReadUInt32(), VictimId = r.ReadUInt64(),
                PosX = r.ReadDouble(), PosY = r.ReadDouble(), PosZ = r.ReadDouble(), RotX = r.ReadSingle(), RotY = r.ReadSingle(), RotZ = r.ReadSingle(), RotW = r.ReadSingle(),
                DestructionReason = r.ReadByte(), VelX = r.ReadSingle(), VelY = r.ReadSingle(), VelZ = r.ReadSingle() }; }
            finally { r.Release(); }
        }
        public static byte[] Serialize(PacketType kind, byte[] bytes) => new[] { (byte)kind }.Concat(bytes).ToArray();
        public static (PacketType, byte[]) Deserialize(byte[] bytes) => ((PacketType)bytes[0], bytes.Skip(1).ToArray());
    }
}
namespace TCAMultiplayer.Sync
{
    internal class WorldInputChannel
    {
        internal double HostTime = 0;
        internal void Submit(WorldInputKind kind, byte[] bytes) { }
        internal void Reject(ulong peer, WorldInput input, WorldInputRejection reason) { }
    }
    internal class RemoteAircraftManager
    {
        internal UniAircraft Aircraft;
        internal int Presentations;
        internal UniAircraft GetAircraft(ulong peer) => Aircraft != null ? Aircraft : null;
        internal bool IsRemoteTarget(Target target) => false;
        internal void RemovePeerForLife(ulong peer, uint life) { }
        internal void PlayPeerDeath(ulong peer, Vector3 position, Quaternion rotation, byte reason, Vector3 velocity)
        {
            Presentations++;
            if (Aircraft == null) return;
            if (reason == AircraftDestructionVfxPacket.ReasonPilotsEjected) Aircraft.Ejections++;
            else if (reason == AircraftDestructionVfxPacket.ReasonCriticalBurning) Aircraft.IsCriticallyDamaged = true;
            else { Aircraft.SetFixtureReason(reason); Aircraft.DestroyAircraft(); }
        }
    }
    internal class Origin
    {
        internal void LocalToAbsolute(Vector3 value, out double x, out double y, out double z) { x = value.x; y = value.y; z = value.z; }
        internal Vector3 AbsoluteToLocal(double x, double y, double z) => new Vector3((float)x, (float)y, (float)z);
    }
    internal sealed partial class NativeWorldReplication
    {
        private sealed class View { internal WorldRecord Record; internal Component Native; internal uint AppliedVersion; }
        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly WorldSyncChannel _states;
        private readonly WorldInputChannel _inputs = new WorldInputChannel();
        private readonly RemoteAircraftManager _remotes = new RemoteAircraftManager();
        private readonly Origin _origin = new Origin();
        private readonly Dictionary<ulong, ulong> _playerObjects = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, ulong> _actorOwners = new Dictionary<ulong, ulong>();
        internal WorldScope Scope => _states.World.Scope;
        internal ReplicatedWorld World => _states.World;
        internal bool Active = true;
        internal int BindAttempts, Deaths;
        internal DeathReportPacket LastLoss;
        internal Action AtDeath;
        internal UniAircraft Candidate;
        internal Target FixtureTarget;
        internal Damageable Primary, Sibling;
        internal WingDamage FixtureWing;
        internal WorldRecord Actor;
        private void ApplyOnlineCombatSettings(UniAircraft aircraft) { }
        internal ulong ResolveTargetId(Target target) => ReferenceEquals(target, null) ? 0UL : 90UL;
        internal Target ResolveTarget(ulong id) => null;
        // The coordinator owns the real binding helper. This boundary double
        // verifies this file calls it and rereads the newly installed body.
        private bool TryBindLocalDamageBody(WorldRecord actor)
        {
            BindAttempts++;
            if (actor.Life != _session.GetLocalPlayer().LifeId || Candidate == null || FixtureTarget == null) return false;
            BindDamage(actor.Id, FixtureTarget); return true;
        }
        internal NativeWorldReplication(bool host = true)
        {
            _session = new GameSession { IsHost = host, LocalPeerId = host ? 1UL : 2UL };
            _connection = new ConnectionManager();
            _states = new WorldSyncChannel(_session, _connection, new WorldScope(42, 9));
            _actorOwners[90] = 1;
            AuthoritativeDeath += report => { Deaths++; LastLoss = report; AtDeath?.Invoke(); };
        }
        internal void Setup(bool bind = true, bool alive = true)
        {
            Actor = World.Create(WorldObjectKind.Aircraft, 2, 7, "F-16", new WorldActorState { Alive = alive, Motion = new AircraftMotion { PlayerId = 2 } }.Serialize());
            SetupNative(bind);
        }
        internal void SetupNative(bool bind)
        {
            Candidate = new UniAircraft(); Primary = new Damageable { HitPoints = 31 };
            Sibling = new Damageable { HitPoints = 64 }; FixtureWing = new WingDamage();
            Primary.CachedTransform.name = "hull"; Primary.CachedTransform.parent = Candidate.CachedTransform;
            Sibling.CachedTransform.name = "wing"; Sibling.CachedTransform.parent = Candidate.CachedTransform;
            FixtureWing.CachedTransform.parent = Candidate.CachedTransform;
            Sibling.Wing = FixtureWing; Candidate.Damage = Primary; Candidate.Children = new[] { Primary, Sibling };
            Primary.Aircraft = Candidate; _remotes.Aircraft = Candidate;
            FixtureTarget = new Target { Aircraft = Candidate }; _playerObjects[2] = Actor.Id;
            if (bind) BindDamage(Actor.Id, FixtureTarget);
            Time.frameCount++;
        }
        internal WorldRecord DamageRecord => World.Objects.Values.SingleOrDefault(r => r.Kind == WorldObjectKind.Damage);
        internal WorldDamageState Snapshot => WorldDamageState.Deserialize(DamageRecord?.Payload);
        internal void Periodic() => CaptureDamage();
        internal void Terminal(bool nativeGone = true)
        {
            Primary.HitPoints = -23; Primary.IsDestroyed = true;
            if (nativeGone) { Candidate.NativeDestroyed = true; Primary.NativeDestroyed = true; Sibling.NativeDestroyed = true; FixtureWing.NativeDestroyed = true; }
            OnAuthoritativeDestruction(new DestroyedEvent { Destroyed = Primary });
        }
        internal void Callback(Damageable damage) => OnAuthoritativeDestruction(new DestroyedEvent { Destroyed = damage });
        internal void Eject() => HandleRemoteDeathReport(new DeathReportPacket { VictimId = 2, LifeId = 7, Reason = "ejected" });
        internal void RestorePending(bool value) => _damageBodies[Actor.Id].RestorePending = value;
        internal void CreatedThisFrame() => _damageBodies[Actor.Id].CreatedFrame = Time.frameCount;
        internal void LoseCachedSibling() => _damageBodies[Actor.Id].Parts.Single(p => ReferenceEquals(p.Damage, Sibling)).Damage = null;
        internal void SetLife(uint life) => _session.GetPlayer(2).LifeId = life;
        internal void SetEpoch(uint epoch) => _session.GetPlayer(2).LoadoutEpoch = epoch;
        internal void ChangeSession() => _session.SessionId++;
        internal void ChangeMatch() => _session.MatchId++;
        internal void BecomeClient() { _session.IsHost = false; _session.LocalPeerId = 2; }
        internal void Flush() => _states.Update(0);
        internal ConnectionManager Connection => _connection;
        internal GameSession Session => _session;
        internal RemoteAircraftManager Remotes => _remotes;
        internal bool Apply(WorldRecord record) => ApplyDamageState(new View { Record = record });
        internal void Receive(WorldRecord record) => _connection.Router.Receive(1, WorldCodec.Record(record));
        internal void AcceptActor(WorldRecord actor) { Receive(actor); Actor = actor; }
        internal WorldInputGate Gate() => new WorldInputGate(_session, Scope);
    }
}
public static class TerminalDamageCaptureTests
{
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static NativeWorldReplication Host(bool capture = true)
    { var r = new NativeWorldReplication(); r.Setup(); if (capture) r.Periodic(); return r; }
    private static WorldDamageState.Part Hull(NativeWorldReplication r) => r.Snapshot.Parts.Single(p => p.Key.StartsWith("hull"));
    private static void TerminalExact(NativeWorldReplication r)
    { Require(r.DamageRecord != null && Hull(r).Destroyed && Hull(r).Hp == -23, "Terminal primary snapshot missing or inexact"); }
    private static NativeWorldReplication Owner(NativeWorldReplication host, bool bind = true)
    {
        var client = new NativeWorldReplication(false); client.AcceptActor(host.Actor); client.SetupNative(bind); return client;
    }
    private static void WireRepair()
    {
        var host = Host(); var old = host.DamageRecord; var client = Owner(host);
        client.Receive(old); host.Terminal(); host.Flush();
        var terminalFrames = host.Connection.Sent.Where(f => WorldCodec.ReadRecord(f.Data)?.Kind == WorldObjectKind.Damage).ToArray();
        Require(terminalFrames.Length == 1 && terminalFrames[0].Reliable, "Terminal damage not coalesced reliably");
        // Discard it after receipt/ACK boundary. Inventory must request the newer record.
        client.Connection.Router.Receive(1, WorldCodec.Inventory(host.World.Inventory()));
        var requests = client.Connection.Sent.Where(f => f.Data[0] == (byte)PacketType.WorldRepairRequest).ToArray();
        Require(requests.Length > 0, "No canonical repair requested for suppressed terminal damage");
        host.Connection.Sent.Clear();
        foreach (var request in requests) host.Connection.Router.Receive(2, request.Data);
        host.Flush();
        foreach (var frame in host.Connection.Sent.Where(f => f.Data[0] == (byte)PacketType.WorldState))
            client.Connection.Router.Receive(1, frame.Data);
        client.Receive(old); // reordered stale snapshot cannot revive the hull
        var repaired = client.World.Objects[host.DamageRecord.Id];
        Require(client.Apply(repaired) && client.Primary.IsDestroyed && client.Primary.Impacts == 1, "Repaired terminal record did not reach lethal impact");
        client.Receive(host.DamageRecord); client.Apply(repaired);
        Require(client.Primary.Impacts == 1, "Duplicate terminal record repeated lethal impact");
    }
    public static int Main()
    {
        var cases = new Dictionary<string, Action>
        {
            ["TerminalBeforeDeath_ExactCachedManagedFields_NoHierarchy"] = () => {
                var r = Host(); var id = r.DamageRecord.Id; r.Sibling.HitPoints = 17;
                r.AtDeath = () => TerminalExact(r); r.Terminal(); TerminalExact(r);
                var wing = r.Snapshot.Parts.Single(p => p.Key.StartsWith("wing"));
                Require(wing.Hp == 17 && !wing.Destroyed && !wing.Detached, "Unity-null sibling was fabricated as destroyed/detached");
                Require(r.DamageRecord.Id == id && r.DamageRecord.Version == 2 && r.Deaths == 1, "Record identity/version/death mismatch");
                Require(Component.DestroyedHierarchyCalls == 0, "Terminal callback queried vanished hierarchy");
            },
            ["TerminalFirstRecord_CreationFrame"] = () => {
                var r = Host(false); r.CreatedThisFrame(); r.Terminal(); TerminalExact(r);
                Require(r.DamageRecord.Version == 1, "First terminal record not created");
            },
            ["TerminalBeforeNativePointersClear_ExactDestroyedSibling"] = () => {
                var r = Host(); r.Sibling.HitPoints = -41; r.Sibling.IsDestroyed = true; r.Terminal(false); TerminalExact(r);
                var wing = r.Snapshot.Parts.Single(p => p.Key.StartsWith("wing"));
                Require(wing.Hp == -41 && wing.Destroyed, "Cached destroyed sibling fields changed");
            },
            ["EjectionThenTerminal_CaptureSurvivesDeathDedupe"] = () => {
                var r = Host(); r.Eject(); Require(!Hull(r).Destroyed && r.Deaths == 1, "Ejection destroyed primary");
                r.Terminal(); TerminalExact(r); var version = r.DamageRecord.Version;
                r.Callback(r.Primary);
                Require(r.Deaths == 1 && r.DamageRecord.Version == version, "Duplicate changed damage version or death count");
            },
            ["MissingRoot_PeriodicPreservesCanonicalState"] = () => {
                var r = Host(); var record = r.DamageRecord; r.Candidate.NativeDestroyed = true; r.Primary.NativeDestroyed = true; r.Periodic();
                Require(ReferenceEquals(record, r.DamageRecord) && !Hull(r).Destroyed && r.Deaths == 0, "Missing root fabricated terminal damage");
            },
            ["RestorePendingAndCreationFrame_PeriodicPreservesState"] = () => {
                var r = Host(); var record = r.DamageRecord; r.Primary.HitPoints = 1; r.RestorePending(true); r.Periodic();
                Require(ReferenceEquals(record, r.DamageRecord), "Restore pending overwrote canonical state");
                r.RestorePending(false); r.CreatedThisFrame(); r.Periodic();
                Require(ReferenceEquals(record, r.DamageRecord), "Creation frame overwrote canonical state");
            },
            ["CriticalAndZeroHpWithoutTerminalFlag_CannotForceCapture"] = () => {
                var r = Host(); r.Candidate.IsCriticallyDamaged = true; r.Primary.HitPoints = 0; r.Callback(r.Primary);
                Require(!Hull(r).Destroyed && r.Deaths == 0 && r.DamageRecord.Version == 1, "Nonterminal primary callback fabricated death");
            },
            ["NonPrimaryDestruction_CannotExplodeHull"] = () => {
                var r = Host(); r.Sibling.IsDestroyed = true; r.Callback(r.Sibling);
                Require(r.Deaths == 0 && !Hull(r).Destroyed && r.DamageRecord.Version == 1, "Wing callback destroyed primary");
            },
            ["MissingCallbackIdentity_CannotExplodeHull"] = () => {
                var r = Host(); r.Callback(null);
                Require(r.Deaths == 0 && r.DamageRecord.Version == 1, "Missing primary identity changed state");
            },
            ["ClientCallbackCannotPublish"] = () => { var r = Host(); r.BecomeClient(); r.Terminal(); Require(r.DamageRecord.Version == 1 && r.Deaths == 0, "Client published terminal damage"); },
            ["OldLifeCallbackCannotPublish"] = () => { var r = Host(); r.SetLife(8); r.Terminal(); Require(r.DamageRecord.Version == 1 && r.Deaths == 0, "Old life published terminal damage"); },
            ["OldSessionCallbackCannotPublish"] = () => { var r = Host(); r.ChangeSession(); r.Terminal(); Require(r.DamageRecord.Version == 1 && r.Deaths == 0, "Old session published terminal damage"); },
            ["OldMatchCallbackCannotPublish"] = () => { var r = Host(); r.ChangeMatch(); r.Terminal(); Require(r.DamageRecord.Version == 1 && r.Deaths == 0, "Old match published terminal damage"); },
            ["TerminalPreservesUnavailablePartPriorState"] = () => {
                var r = Host(); r.LoseCachedSibling(); r.Terminal(); TerminalExact(r);
                var wing = r.Snapshot.Parts.Single(p => p.Key.StartsWith("wing"));
                Require(wing.Hp == 64 && !wing.Destroyed && !wing.Detached, "Absent cached part lost prior canonical state");
            },
            ["TerminalPreservesPreviouslyDetachedPart"] = () => {
                var r = Host(); r.FixtureWing.CachedTransform.parent = null; r.Periodic(); r.Terminal(); TerminalExact(r);
                Require(r.Snapshot.Parts.Single(p => p.Key.StartsWith("wing")).Detached, "Terminal snapshot forgot prior detachment");
            },
            ["SameLifeHuskBeforeFirstBinding_InitializesThenApplies"] = () => {
                var r = new NativeWorldReplication(); r.Setup(alive: false); r.Periodic(); r.Terminal(); var client = Owner(r, false);
                Require(!client.Apply(r.DamageRecord) && client.BindAttempts == 1, "Owner husk was acknowledged without binding/initialization");
                Time.frameCount++; Require(client.Apply(r.DamageRecord) && client.Primary.IsDestroyed, "Bound owner husk never received lethal impact");
            },
            ["ActualAbsentDeadBody_LateEntryAccepted"] = () => {
                var r = new NativeWorldReplication(); r.Setup(alive: false); r.Periodic(); r.Terminal();
                var client = new NativeWorldReplication(false); client.AcceptActor(r.Actor);
                Require(client.Apply(r.DamageRecord) && client.BindAttempts == 1, "Absent dead late-entry actor did not finish");
            },
            ["OldActorCannotBindNewLifeHusk"] = () => {
                var r = new NativeWorldReplication(); r.Setup(alive: false); r.Periodic(); r.Terminal();
                var client = Owner(r, false); client.SetLife(8); client.Apply(r.DamageRecord);
                Require(!client.Primary.IsDestroyed && client.Primary.Impacts == 0, "Old actor bound the replacement life");
            },
            ["TerminalPrimaryMissingLocalWing_DoesNotBlockExplosion"] = () => {
                var r = Host(); r.Terminal(); var client = Owner(r);
                client.Sibling.NativeDestroyed = true; client.FixtureWing.NativeDestroyed = true;
                Require(client.Apply(r.DamageRecord) && client.Primary.IsDestroyed && client.Primary.Impacts == 1, "Missing local wing blocked authoritative primary destruction");
            },
            ["LivingPrimaryMissingLocalWing_StillRequiresRecovery"] = () => {
                var r = Host(); var client = Owner(r); client.FixtureWing.NativeDestroyed = true;
                Require(!client.Apply(r.DamageRecord) && !client.Primary.IsDestroyed, "Live-body replica recovery bypassed");
            },
            ["TerminalAfterLoss_RealChannelInventoryRepair_ReorderDuplicate"] = WireRepair,
            ["OldScopeAndLifePayloads_CannotDamageReplacement"] = () => {
                var r = Host(); r.Terminal(); var client = Owner(r);
                var wrongLife = new WorldRecord(r.Scope, r.DamageRecord.Id, 2, WorldObjectKind.Damage, 2, 8, "F-16", r.DamageRecord.Payload);
                Require(!client.Apply(wrongLife) && !client.Primary.IsDestroyed, "Life mismatch reached native impact");
                var wrongScope = new WorldRecord(new WorldScope(43, 9), r.DamageRecord.Id, 2, WorldObjectKind.Damage, 2, 7, "F-16", r.DamageRecord.Payload);
                client.Receive(wrongScope); Require(client.DamageRecord == null, "World channel accepted wrong scope");
            },
            ["RearmInputScope_UnchangedByTerminalCapture"] = () => {
                var r = Host(); r.SetEpoch(3); var gate = r.Gate();
                var input = new WorldInput { Scope = r.Scope, Life = 7, LoadoutEpoch = 2, Kind = WorldInputKind.Rearm, Sequence = 1, Payload = Array.Empty<byte>() };
                Require(gate.Accept(2, input, 0) == WorldInputRejection.Loadout, "Stale rearm epoch accepted");
                input.LoadoutEpoch = 3; Require(gate.Accept(2, input, 0) == WorldInputRejection.None, "Current rearm epoch rejected");
                r.Terminal(); input.Life = 6; input.Sequence++;
                Require(gate.Accept(2, input, 0) == WorldInputRejection.Life, "Stale life input accepted after terminal capture");
            }
        };
        CanonicalExplosionPresentationTests.AddCases(cases);
        int failures = 0;
        foreach (var test in cases)
        {
            Component.DestroyedHierarchyCalls = 0;
            try { test.Value(); Console.WriteLine("PASS " + test.Key); }
            catch (Exception error) { failures++; Console.WriteLine("FAIL " + test.Key + ": " + error.Message); }
        }
        Console.WriteLine($"{cases.Count - failures} passed; {failures} failed; {cases.Count} cases. Managed boundary only; no game execution.");
        return failures == 0 ? 0 : 1;
    }
}
#endif
