// Isolated runner only. Production methods are copied verbatim by the adjacent
// ps1; this file supplies scenarios and the remaining managed/native boundaries.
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

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private readonly Dictionary<uint, ulong> _campaignObjects = new Dictionary<uint, ulong>();
        private readonly Dictionary<ulong, double> _retireAt = new Dictionary<ulong, double>();
        internal Component CampaignRoot;
        internal JVehicle2 CampaignVehicle;
        internal uint Entity = 10;
        internal WorldRecord CampaignActor => World.Objects[_campaignObjects[Entity]];
        internal CampaignEntityStatePacket CampaignPacket => PacketSerializer.DeserializeCampaignEntityState(CampaignActor.Payload);
        internal bool PrimaryBound => _damageBodies.TryGetValue(CampaignActor.Id, out var body)
            && ReferenceEquals(body.Primary, Primary);
        internal bool HasPrimary => _damageBodies.TryGetValue(CampaignActor.Id, out var body)
            && !ReferenceEquals(body.Primary, null);
        // These other coordinator hooks are outside this fixture's native scope.
        private bool IsNativeActorRestorePending(ulong owner) => false;
        private bool IsNativeActorRestoring(ulong owner) => false;
        private static void MarkNativeMismatch(View view) { }
        private void BindTarget(ulong id, Target target)
        { _actorOwners[id] = 0; BindDamage(id, target); }

        internal void CampaignSetup(bool aircraft = false, bool foreignPrimary = false, bool damageFirst = true)
        {
            CaptureCampaignState(CampaignTerminalCaptureFixture.Packet(aircraft: aircraft), null);
            CampaignNative(aircraft, foreignPrimary);
            if (damageFirst) Periodic();
        }
        internal void CampaignNative(bool aircraft = false, bool foreignPrimary = false)
        {
            Primary = new Damageable { HitPoints = 100 };
            Sibling = new Damageable { HitPoints = 64 };
            FixtureWing = new WingDamage();
            if (aircraft)
            {
                Candidate = new UniAircraft { Damage = Primary };
                CampaignRoot = Candidate;
                Primary.Aircraft = Candidate;
                FixtureTarget = new Target { Aircraft = Candidate };
            }
            else
            {
                CampaignVehicle = new JVehicle2 { Damage = foreignPrimary ? new Damageable { IsDestroyed = true } : Primary };
                CampaignRoot = CampaignVehicle;
                FixtureTarget = new Target { Vehicle = CampaignVehicle };
            }
            Primary.CachedTransform.name = "hull";
            Primary.CachedTransform.parent = CampaignRoot.CachedTransform;
            Sibling.CachedTransform.name = "turret";
            Sibling.CachedTransform.parent = CampaignRoot.CachedTransform;
            FixtureWing.CachedTransform.parent = CampaignRoot.CachedTransform;
            Sibling.Wing = FixtureWing;
            CampaignRoot.Children = new[] { Primary, Sibling };
            // Use the real binder: never install or repair Primary in the test.
            BindTarget(CampaignActor.Id, FixtureTarget);
            Time.frameCount++;
        }
        internal void PublishCampaign(CampaignEntityStatePacket packet) => CaptureCampaignState(packet, null);
        internal void DestroyCampaignRoot(bool destroyed = true, int hp = 0)
        {
            Primary.IsDestroyed = destroyed; Primary.HitPoints = hp;
            CampaignRoot.NativeDestroyed = true; Primary.NativeDestroyed = true;
            Sibling.NativeDestroyed = true; FixtureWing.NativeDestroyed = true; FixtureTarget.NativeDestroyed = true;
        }
        internal void MissingCampaignBody() => _damageBodies.Remove(CampaignActor.Id);
        internal void MissingCampaignPrimary() => _damageBodies[CampaignActor.Id].Primary = null;
        internal void MissingCampaignSibling() => _damageBodies[CampaignActor.Id].Parts.Single(p => ReferenceEquals(p.Damage, Sibling)).Damage = null;
        internal void RebindAbsentNativePrimary()
        { CampaignVehicle.Damage = null; _damageBodies.Remove(CampaignActor.Id); BindTarget(CampaignActor.Id, FixtureTarget); }
        internal bool CampaignTerminalMatches(WorldDamageState state, out bool rebuild)
            => DamageMatches(_damageBodies[CampaignActor.Id], state, true, out rebuild);
        internal void CampaignPendingCreation()
        { var body = _damageBodies[CampaignActor.Id]; body.RestorePending = true; body.CreatedFrame = Time.frameCount; }
        internal void CampaignPendingRetirement() => _retireAt[CampaignActor.Id] = 0;
        internal bool CampaignRetires => _retireAt.ContainsKey(CampaignActor.Id);
        internal void ReceiveCampaign(WorldRecord actor)
        { Receive(actor); Entity = PacketSerializer.DeserializeCampaignEntityState(actor.Payload).EntityId; _campaignObjects[Entity] = actor.Id; }
        internal void NewScope(WorldScope scope)
        {
            _session.SessionId = scope.Session; _session.MatchId = scope.Match;
            _states.Reset(scope); _campaignObjects.Clear(); _damageBodies.Clear(); _retireAt.Clear();
        }
    }
}

public static class CampaignTerminalCaptureFixture
{
    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
    internal static CampaignEntityStatePacket Packet(bool alive = true, bool aircraft = false) => new CampaignEntityStatePacket
    {
        EntityId = 10, EntityType = aircraft ? CampaignEntityStatePacket.EntityTypeAircraft : CampaignEntityStatePacket.EntityTypeVehicle,
        SequenceNumber = 10, DataName = aircraft ? "F-16" : "M113", FactionName = "USSR", Coalition = 1,
        PosX = 123456.125, PosY = 845.25, PosZ = -98765.75,
        RotX = .1f, RotY = .2f, RotZ = .3f, RotW = .9f,
        VelX = 14.5f, VelY = -2.25f, VelZ = 7.75f,
        AngVelX = .25f, AngVelY = -.5f, AngVelZ = .75f,
        Timestamp = 12, Flags = 3, IsAlive = alive,
        Turrets = new[] { new TurretAimState { Flags = TurretAimState.FlagLauncherState | TurretAimState.FlagRadarState,
            LauncherMissiles = 3, RadarActive = true, RadarTargetId = 91 } }, AirDefenseFormation = "formation"
    };
    private static CampaignEntityStatePacket MissingRootPacket(bool destroyed = false, bool aircraft = false)
    {
        var p = Packet(false, aircraft); p.SequenceNumber = 11; p.Destroyed = destroyed; p.Timestamp = 13;
        p.Coalition = 0; p.PosX = p.PosY = p.PosZ = 0;
        p.RotX = p.RotY = p.RotZ = 0; p.RotW = 1;
        p.VelX = p.VelY = p.VelZ = p.AngVelX = p.AngVelY = p.AngVelZ = 0;
        p.Turrets = null; return p;
    }
    private static NativeWorldReplication Host(bool aircraft = false, bool foreignPrimary = false, bool damageFirst = true)
    { var host = new NativeWorldReplication(); host.CampaignSetup(aircraft, foreignPrimary, damageFirst); return host; }
    private static NativeWorldReplication Client(NativeWorldReplication host, bool native = false)
    {
        var client = new NativeWorldReplication(false); client.ReceiveCampaign(host.CampaignActor);
        if (native) client.CampaignNative(host.CampaignActor.Kind == WorldObjectKind.CampaignAircraft); return client;
    }
    private static WorldDamageState.Part Hull(NativeWorldReplication replica)
        => replica.Snapshot.Parts.Single(p => p.Key.StartsWith("hull", StringComparison.Ordinal));
    private static void ExactDeath(NativeWorldReplication replica, int hp = 0)
    {
        var p = replica.CampaignPacket;
        Require(!p.IsAlive && p.Destroyed, $"actor alive={p.IsAlive} destroyed={p.Destroyed}; expected false/true");
        var hull = Hull(replica);
        Require(hull.Destroyed && hull.Hp == hp, $"damage HP={hull.Hp} destroyed={hull.Destroyed}; expected {hp}/true");
        Require(replica.Snapshot.Actor == replica.CampaignActor.Id, "Damage points to another object");
        Require(p.DataName == replica.CampaignActor.Archetype && p.EntityId == replica.Entity
            && p.EntityType == (replica.CampaignActor.Kind == WorldObjectKind.Vehicle ? 2 : 1), "Campaign packet identity differs from shared actor");
    }
    private static void SamePose(CampaignEntityStatePacket expected, CampaignEntityStatePacket actual)
    {
        Require(expected.Coalition == actual.Coalition, $"coalition {actual.Coalition}; expected {expected.Coalition}");
        Require(expected.PosX == actual.PosX && expected.PosY == actual.PosY && expected.PosZ == actual.PosZ, "Position changed");
        Require(expected.RotX == actual.RotX && expected.RotY == actual.RotY && expected.RotZ == actual.RotZ && expected.RotW == actual.RotW, "Rotation changed");
        Require(expected.VelX == actual.VelX && expected.VelY == actual.VelY && expected.VelZ == actual.VelZ, "Linear velocity changed");
        Require(expected.AngVelX == actual.AngVelX && expected.AngVelY == actual.AngVelY && expected.AngVelZ == actual.AngVelZ, "Angular velocity changed");
    }
    private static void Terminal(NativeWorldReplication host, int hp = 0)
    { host.DestroyCampaignRoot(hp: hp); host.PublishCampaign(MissingRootPacket(aircraft: host.CampaignActor.Kind == WorldObjectKind.CampaignAircraft)); }
    private static void NoNewIdentity(NativeWorldReplication host, WorldRecord actor, WorldRecord damage, ulong highWater)
    {
        Require(host.CampaignActor.Id == actor.Id && host.CampaignActor.Owner == actor.Owner && host.CampaignActor.Life == actor.Life
            && host.CampaignActor.Kind == actor.Kind && host.CampaignActor.Archetype == actor.Archetype, "Actor identity changed");
        Require(host.DamageRecord.Id == damage.Id && host.DamageRecord.Owner == damage.Owner && host.DamageRecord.Life == damage.Life, "Damage identity changed");
        Require(host.World.Inventory().HighWater == highWater, "Capture allocated a new object ID");
        Require(host.Session.Players.All(p => p.Value.LifeId == 7 && p.Value.IsAlive && !p.Value.IsAwaitingRespawn), "Campaign death changed player life");
    }
    private static void WireRepair(bool damageFirst, bool aircraft = false)
    {
        var host = Host(aircraft); var actor = host.CampaignActor; var damage = host.DamageRecord;
        var client = Client(host); client.Receive(damage);
        int accepted = 0, removed = 0;
        client.World.Changed += record => accepted++;
        client.World.Removed += id => removed++;
        Terminal(host); host.Flush();
        var frames = host.Connection.Sent.Where(f => f.Data[0] == (byte)PacketType.WorldState).ToArray();
        Require(frames.Length == 2 && frames.All(f => f.Reliable), "Actor and damage must both be sent reliably");
        // Drop both final records after the reliable transport boundary. Real
        // inventory/request handlers must repair both without native recreation.
        client.Connection.Router.Receive(1, WorldCodec.Inventory(host.World.Inventory()));
        var requests = client.Connection.Sent.Where(f => f.Data[0] == (byte)PacketType.WorldRepairRequest).ToArray();
        Require(requests.Length > 0, "Missing terminal records did not request repair");
        host.Connection.Sent.Clear();
        foreach (var request in requests) host.Connection.Router.Receive(2, request.Data);
        host.Flush();
        frames = host.Connection.Sent.Where(f => f.Data[0] == (byte)PacketType.WorldState).ToArray();
        Require(frames.Length == 2, "Repair must include updated actor and damage");
        foreach (var f in frames.OrderBy(f => (WorldCodec.ReadRecord(f.Data).Kind == WorldObjectKind.Damage) == damageFirst ? 0 : 1))
            client.Connection.Router.Receive(1, f.Data);
        client.Receive(actor); client.Receive(damage);
        client.Receive(host.CampaignActor); client.Receive(host.DamageRecord);
        ExactDeath(client);
        Require(client.World.Objects.Count == 2 && client.CampaignActor.Version == host.CampaignActor.Version
            && client.DamageRecord.Version == host.DamageRecord.Version, "Duplicate/reorder changed object set or versions");
        Require(accepted == 2 && removed == 0, "Repair/duplicate repeated Changed notification or removed a retained actor");
        Require(client.Apply(client.DamageRecord), "Absent terminal campaign body did not finish native application");
    }
    public static int Main()
    {
        var cases = new Dictionary<string, Action>
        {
            ["Campaign_ActualBindDamageRetainsOwnedVehiclePrimary"] = () => {
                var r = Host(); Require(r.PrimaryBound, "Actual BindDamage left vehicle Primary null");
            },
            ["Campaign_ActualBindDamageRejectsForeignVehiclePrimary"] = () => {
                var r = Host(foreignPrimary: true); Require(!r.HasPrimary, "Foreign vehicle.Damage adopted as owned primary");
                r.DestroyCampaignRoot(); r.PublishCampaign(MissingRootPacket());
                Require(!r.CampaignPacket.Destroyed && Hull(r).Hp == 100 && !Hull(r).Destroyed, "Foreign primary fabricated vehicle death");
            },
            ["Campaign_ActualBindDamageHandlesAbsentVehiclePrimary"] = () => {
                var r = Host(); var damage = r.DamageRecord; r.RebindAbsentNativePrimary();
                Require(!r.HasPrimary, "Absent vehicle.Damage inferred from arbitrary part");
                Terminal(r); Require(!r.CampaignPacket.Destroyed && ReferenceEquals(damage, r.DamageRecord), "Absent primary fabricated destruction");
            },
            ["Campaign_FakeNullRootExactTerminalDamageAndFlag"] = () => {
                var r = Host(); r.Sibling.HitPoints = 17;
                r.Primary.MostRecentDamage = new DamageSource(100, 0, 0, 0, new Target(), null, new Vector3(), true, "fixture-shell");
                var actor = r.CampaignActor; var damage = r.DamageRecord; var high = r.World.Inventory().HighWater;
                Terminal(r); Console.WriteLine($"MEASURE primaryBound={r.PrimaryBound} actorDestroyed={r.CampaignPacket.Destroyed} damageHp={Hull(r).Hp} damageDestroyed={Hull(r).Destroyed}");
                ExactDeath(r); NoNewIdentity(r, actor, damage, high);
                var other = r.Snapshot.Parts.Single(p => p.Key.StartsWith("turret"));
                Require(other.Hp == 17 && !other.Destroyed && !other.Detached, "Fake-null sibling invented damage/detachment");
                Require(r.Snapshot.Attacker == 90 && r.Snapshot.AttackerPeer == 1 && r.Snapshot.Weapon == "fixture-shell", "Exact attacker/weapon lost");
                Require(r.Snapshot.AircraftDestructionReason == WorldDamageState.NoAircraftDestructionReason, "Vehicle gained aircraft destruction reason");
                Require(!ReferenceEquals(r.CampaignRoot, null) && r.CampaignRoot == null && r.Primary == null, "Native fake-null precondition missing");
            },
            ["Campaign_TerminalCapturePreservesNegativeHpExactly"] = () => { var r = Host(); Terminal(r, -27); ExactDeath(r, -27); },
            ["Campaign_MissingRootRestoresAllPriorPoseAndCoalition"] = () => {
                var r = Host(); var prior = r.CampaignPacket; Terminal(r); SamePose(prior, r.CampaignPacket);
                Require(r.CampaignPacket.SequenceNumber == 11 && r.CampaignPacket.Timestamp == 13 && r.CampaignPacket.Turrets == null, "Terminal metadata replaced by old packet");
            },
            ["Campaign_MissingBodyPreservesPoseWithoutInventingDamage"] = () => {
                var r = Host(); var prior = r.CampaignPacket; var damage = r.DamageRecord;
                r.MissingCampaignBody(); r.PublishCampaign(MissingRootPacket()); SamePose(prior, r.CampaignPacket);
                Require(!r.CampaignPacket.Destroyed && ReferenceEquals(damage, r.DamageRecord), "Absent body fabricated destruction");
            },
            ["Campaign_QuietRemovalRemainsQuietWithZeroHpWithoutFlag"] = () => {
                var r = Host(); var damage = r.DamageRecord;
                r.DestroyCampaignRoot(destroyed: false); r.PublishCampaign(MissingRootPacket());
                Require(!r.CampaignPacket.IsAlive && !r.CampaignPacket.Destroyed && ReferenceEquals(damage, r.DamageRecord), "Quiet removal became death");
            },
            ["Campaign_NoPrimaryDoesNotInferDeathFromDestroyedPart"] = () => {
                var r = Host(); var damage = r.DamageRecord; r.MissingCampaignPrimary(); Terminal(r);
                Require(!r.CampaignPacket.Destroyed && ReferenceEquals(damage, r.DamageRecord), "Part-only state invented primary death");
            },
            ["Campaign_TerminalRetainsMissingSiblingPriorDamage"] = () => {
                var r = Host(); r.MissingCampaignSibling(); Terminal(r); ExactDeath(r);
                var sibling = r.Snapshot.Parts.Single(p => p.Key.StartsWith("turret"));
                Require(sibling.Hp == 64 && !sibling.Destroyed && !sibling.Detached, "Missing cached sibling lost prior state");
            },
            ["Campaign_TerminalRetainsPriorDetachedSibling"] = () => {
                var r = Host(); r.FixtureWing.CachedTransform.parent = null; r.Periodic(); Terminal(r); ExactDeath(r);
                Require(r.Snapshot.Parts.Single(p => p.Key.StartsWith("turret")).Detached, "Prior detachment lost");
            },
            ["Campaign_LiveDyingBodyUsesCurrentPoseAndCoalition"] = () => {
                var r = Host(); r.Primary.IsDestroyed = true; r.Primary.HitPoints = 0;
                var current = Packet(false); current.Coalition = 2; current.PosX += 88; current.PosY += 12; current.PosZ -= 64;
                current.RotX = .4f; current.RotY = .5f; current.RotZ = .6f; current.RotW = .7f;
                current.VelX = 33; current.VelY = 44; current.VelZ = 55;
                current.AngVelX = 6; current.AngVelY = 7; current.AngVelZ = 8;
                r.PublishCampaign(current); SamePose(current, r.CampaignPacket); ExactDeath(r);
            },
            ["Campaign_LiveQuietRemovalUsesCurrentPoseWithoutInventingDeath"] = () => {
                var r = Host(); var damage = r.DamageRecord; var current = MissingRootPacket();
                r.PublishCampaign(current); SamePose(current, r.CampaignPacket);
                Require(!r.CampaignPacket.Destroyed && ReferenceEquals(damage, r.DamageRecord), "Live quiet removal became destruction");
            },
            ["Campaign_LivingPacketDoesNotUseTerminalFallback"] = () => {
                var r = Host(); r.DestroyCampaignRoot(); var current = MissingRootPacket(); current.IsAlive = true;
                r.PublishCampaign(current); SamePose(current, r.CampaignPacket);
                Require(!r.CampaignPacket.Destroyed && Hull(r).Hp == 100, "Living update invoked terminal damage path");
            },
            ["Campaign_ExistingDestroyedPacketRemainsDestroyedWithoutBody"] = () => {
                var r = Host(); r.MissingCampaignBody(); r.PublishCampaign(MissingRootPacket(true));
                Require(r.CampaignPacket.Destroyed, "Native terminal flag cleared without body");
            },
            ["Campaign_TerminalBypassesCreationAndRestorePending"] = () => {
                var r = Host(damageFirst: false); r.CampaignPendingCreation(); Terminal(r); ExactDeath(r);
                Require(r.World.Objects.Count == 2 && r.DamageRecord.Version == 1, "First damage record not captured");
            },
            ["Campaign_UnknownDeadEntityCannotAllocate"] = () => {
                var r = new NativeWorldReplication(); r.PublishCampaign(MissingRootPacket(true));
                Require(r.World.Objects.Count == 0 && r.World.Inventory().HighWater == 0, "Unknown death allocated identity");
            },
            ["Campaign_HostAuthorityAndFlightPhaseGates"] = () => {
                var r = Host(); var actor = r.CampaignActor; var damage = r.DamageRecord; r.DestroyCampaignRoot();
                r.Active = false; r.PublishCampaign(MissingRootPacket()); r.Active = true;
                r.Session.StateMachine.CurrentState = GameState.Lobby; r.PublishCampaign(MissingRootPacket());
                r.Session.StateMachine.CurrentState = GameState.InGame; r.BecomeClient(); r.PublishCampaign(MissingRootPacket());
                Require(ReferenceEquals(actor, r.CampaignActor) && ReferenceEquals(damage, r.DamageRecord), "Inactive/client/outside-flight capture published");
            },
            ["Campaign_DuplicateCaptureNoNewIdsPlayerDeathsOrScores"] = () => {
                var r = Host(); var scoreState = new WorldScoreState { Players = new[] { new WorldScoreState.Player { Id = 1, Kills = 2, Deaths = 3 } }, TeamKills = new[] { 2, 0, 0, 0 } };
                var score = r.World.Create(WorldObjectKind.Scores, 1, 0, "scores", scoreState.Serialize());
                int scoreEvents = 0; r.World.Changed += record => { if (record.Kind == WorldObjectKind.Scores) scoreEvents++; };
                var actor = r.CampaignActor; var damage = r.DamageRecord; var high = r.World.Inventory().HighWater;
                var ids = r.World.Objects.Keys.OrderBy(id => id).ToArray();
                r.CampaignPendingRetirement(); Terminal(r); var terminalDamage = r.DamageRecord;
                for (int i = 0; i < 4; i++) { r.PublishCampaign(MissingRootPacket()); r.Callback(r.Primary); }
                ExactDeath(r); NoNewIdentity(r, actor, damage, high);
                Require(ReferenceEquals(terminalDamage, r.DamageRecord) && !r.CampaignRetires, "Repeated capture changed damage or retired final state");
                Require(r.Deaths == 0 && scoreEvents == 0 && ReferenceEquals(score, r.World.Objects[score.Id]), "Campaign path emitted player death or mutated scores");
                Require(ids.SequenceEqual(r.World.Objects.Keys.OrderBy(id => id)), "Campaign death changed world object keys");
                r.Flush(); Require(r.Connection.Sent.All(f => f.Data[0] == (byte)PacketType.WorldState || f.Data[0] == (byte)PacketType.WorldInventory), "Capture emitted a parallel event");
            },
            ["Campaign_DroppedTerminalRepairActorFirst"] = () => WireRepair(false),
            ["Campaign_DroppedTerminalRepairDamageFirst"] = () => WireRepair(true),
            ["Campaign_AircraftDroppedTerminalRepairActorFirst"] = () => WireRepair(false, true),
            ["Campaign_AircraftDroppedTerminalRepairDamageFirst"] = () => WireRepair(true, true),
            ["Campaign_StaleScopeAndChangedIdentityRejectedByRealChannel"] = () => {
                var r = Host(); Terminal(r); var client = Client(r); client.Receive(r.DamageRecord);
                int changed = 0; client.World.Changed += record => changed++;
                foreach (var record in new[] { r.CampaignActor, r.DamageRecord })
                {
                    foreach (var scope in new[] { new WorldScope(43, 9), new WorldScope(42, 10) })
                        client.Receive(new WorldRecord(scope, record.Id, record.Version + 10, record.Kind, record.Owner, record.Life, record.Archetype, record.Payload));
                    client.Receive(new WorldRecord(record.Scope, record.Id, record.Version + 10, record.Kind, record.Owner, 99, record.Archetype, record.Payload));
                    client.Receive(new WorldRecord(record.Scope, record.Id, record.Version + 10, record.Kind, 99, record.Life, record.Archetype, record.Payload));
                    client.Receive(new WorldRecord(record.Scope, record.Id, record.Version + 10, record.Kind, record.Owner, record.Life, "replacement", record.Payload));
                    client.Receive(new WorldRecord(record.Scope, record.Id, record.Version + 10, WorldObjectKind.Bullet, record.Owner, record.Life, record.Archetype, record.Payload));
                    client.Receive(record);
                }
                Require(changed == 0 && client.World.Objects.Count == 2, "Stale/duplicate/identity-swapped record accepted");
                ExactDeath(client);
            },
            ["Campaign_OldTerminalCannotKillSameIdInNewMatch"] = () => {
                foreach (bool aircraft in new[] { false, true }) foreach (var scope in new[] { new WorldScope(42, 10), new WorldScope(43, 9) }) {
                    var old = Host(aircraft); Terminal(old); var replacement = Host(aircraft); replacement.NewScope(scope); replacement.CampaignSetup(aircraft);
                    var client = new NativeWorldReplication(false); client.NewScope(scope); client.ReceiveCampaign(replacement.CampaignActor); client.Receive(replacement.DamageRecord);
                    Require(old.CampaignActor.Id == replacement.CampaignActor.Id && old.DamageRecord.Id == replacement.DamageRecord.Id, "Numeric ID reuse precondition missing");
                    client.Receive(old.CampaignActor); client.Receive(old.DamageRecord);
                    client.Connection.Router.Receive(1, WorldCodec.Inventory(old.World.Inventory()));
                    Require(client.CampaignPacket.IsAlive && !Hull(client).Destroyed && Hull(client).Hp == 100, "Old scope killed reused numeric object ID");
                }
            },
            ["Campaign_VehicleClientDamageMatchesNoAircraftReasonOrDuplicateImpact"] = () => {
                var r = Host(); var client = Client(r, native: true); Terminal(r);
                client.Receive(r.CampaignActor); client.Receive(r.DamageRecord);
                Require(client.Apply(r.DamageRecord), "Vehicle terminal damage failed native boundary application");
                Require(client.Primary.IsDestroyed && client.Primary.HitPoints == 0 && client.Primary.Impacts == 1, "Lethal vehicle impact not applied exactly once");
                Require(client.Apply(r.DamageRecord) && client.Primary.Impacts == 1 && client.Deaths == 0, "Vehicle DamageMatches duplicated impact/player loss");
                Require(client.Snapshot.AircraftDestructionReason == 255, "Vehicle packet included aircraft reason");
            },
            ["Campaign_VehicleTerminalMissingSiblingDoesNotBlockPrimary"] = () => {
                var r = Host(); var client = Client(r, native: true); Terminal(r);
                client.Sibling.NativeDestroyed = true; client.FixtureWing.NativeDestroyed = true;
                Require(client.Apply(r.DamageRecord) && client.Primary.IsDestroyed && client.Primary.Impacts == 1, "Missing vehicle sibling blocked terminal primary");
            },
            ["Campaign_VehicleDamageMatchesFakeNullNoAircraftReason"] = () => {
                var r = Host(); Terminal(r); var state = r.Snapshot;
                Require(state.AircraftDestructionReason == 255 && r.CampaignTerminalMatches(state, out bool rebuild) && !rebuild,
                    "Terminal vehicle managed primary did not match without aircraft reason");
                state.AircraftDestructionReason = 0;
                Require(!r.CampaignTerminalMatches(state, out rebuild), "Vehicle matched an aircraft-only destruction reason");
            },
            ["Campaign_CampaignAircraftPreservesAllNativeReasonsWithoutPlayerDeath"] = () => {
                for (byte reason = 0; reason <= 3; reason++) {
                    var r = Host(aircraft: true); r.Candidate.SetFixtureReason(reason); Terminal(r); ExactDeath(r);
                    Require(r.Snapshot.AircraftDestructionReason == reason && r.Deaths == 0, "Campaign aircraft reason lost or player death emitted");
                }
            }
        };
        int failures = 0;
        foreach (var test in cases)
        {
            Component.DestroyedHierarchyCalls = 0;
            try { test.Value(); Require(Component.DestroyedHierarchyCalls == 0, "Destroyed native hierarchy was queried"); Console.WriteLine("PASS " + test.Key); }
            catch (Exception error) { failures++; Console.WriteLine("FAIL " + test.Key + ": " + error.Message); }
        }
        Console.WriteLine($"Campaign: {cases.Count - failures} passed; {failures} failed; {cases.Count} cases.");
        // Existing owner/explosion/life/rearm regression suite, unmodified test
        // bodies, runs against the same full production damage adapter.
        int playerResult = TerminalDamageCaptureTests.Main();
        Console.WriteLine("Managed boundary only: no game launch, native explosion rendering, real event bus/score tracker, Internet/Steam or performance claim.");
        return failures == 0 && playerResult == 0 ? 0 : 1;
    }
}
#endif
