// C:-isolated source fixture only; see the adjacent runner for exact production
// extracts and explicit engine/session/scheduler boundaries.
#if OWNER_REPAIR_RECEIPT_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Falcon.Damage;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private readonly Dictionary<ulong, View> _views = new Dictionary<ulong, View>();
        private readonly Dictionary<ulong, UniAircraft> _restoringActors = new Dictionary<ulong, UniAircraft>();
        private readonly NativeViewSchedule _viewSchedule = new NativeViewSchedule();
        // Target lookup is a boundary double; let distinct native hit sources
        // resolve to distinct canonical attackers without changing existing cases.
        private readonly Dictionary<Target, ulong> _receiptTargetIds = new Dictionary<Target, ulong>();
        private bool _disposed = false;
        internal long NativeChecks, NativeMismatches, NativeRepairs;
        internal int ReceiptFactoryCalls;

        // Narrow dispatcher boundary. The adapter, readback and receipt are real.
        private bool TryApply(View view)
        {
            if (view.Record.Kind != WorldObjectKind.Damage)
                throw new InvalidOperationException("Fixture dispatch outside damage");
            return ApplyDamageState(view);
        }
        internal void ReceiptSetup(int hull = 100, int wing = 100)
        {
            // Keep host=1 and receiving peer=2 consistent with the actual world
            // channel. This aircraft belongs to the host, not the client.
            Actor = World.Create(WorldObjectKind.Aircraft, _session.LocalPeerId, 7, "F-16",
                new WorldActorState { Alive = true, Motion = new AircraftMotion { PlayerId = _session.LocalPeerId } }.Serialize());
            SetupNative(bind: false);
            _playerObjects.Remove(2); _playerObjects[Actor.Owner] = Actor.Id;
            _actorOwners[90] = 2; // A distinct attacking peer in the existing target double.
            Primary.HitPoints = hull; Sibling.HitPoints = wing;
            BindDamage(Actor.Id, FixtureTarget);
            Time.frameCount++;
            CaptureDamage();
            InvalidateRepairView(DamageRecord);
        }
        internal void ReceiptReplaceRoot(int factoryHull = 100, int factoryWing = 100)
        {
            // Admission and factory are boundaries, not an imitation of their
            // coordinator. Invalidation, binding and receipt methods are real.
            _restoringActors[Actor.Id] = Candidate;
            InvalidateRepairView(DamageRecord);
            Candidate.NativeDestroyed = true; FixtureTarget.NativeDestroyed = true;
            Primary.NativeDestroyed = true; Sibling.NativeDestroyed = true; FixtureWing.NativeDestroyed = true;
            SetupNative(bind: false);
            _playerObjects.Remove(2); _playerObjects[Actor.Owner] = Actor.Id;
            Primary.HitPoints = factoryHull; Sibling.HitPoints = factoryWing;
            BindDamage(Actor.Id, FixtureTarget);
            ReceiptFactoryCalls++;
        }
        internal bool ReceiptApply(double now = 1) => ApplyAndVerify(_views[DamageRecord.Id], now);
        internal bool ReceiptFinish() => FinishLocalNativeRepair();
        internal bool ReceiptVerified => _views[DamageRecord.Id].Application.IsVerified(DamageRecord.Version);
        internal uint ReceiptVersion => _views[DamageRecord.Id].Application.VerifiedVersion;
        internal bool ReceiptPending => _damageBodies[Actor.Id].RestorePending;
        internal object ReceiptBody => _damageBodies[Actor.Id];
        internal ulong ReceiptRecordId => _damageBodies[Actor.Id].RecordId;
        internal int ReceiptPartIndexCount => _damageParts.Count;
        internal int ReceiptWingIndexCount => _damageWings.Count;
        internal void ReceiptBindAgain() => BindDamage(Actor.Id, FixtureTarget);
        internal bool ReceiptAuthorizeHit(DamageSource source) => ApplyNativeDamage(Primary, source, false);
        internal bool ReceiptNativeHit(int amount, ulong actor, ulong peer, string weapon, bool causedByWeapon = true)
        {
            var target = new Target(); _receiptTargetIds[target] = actor; _actorOwners[actor] = peer;
            if (_session.GetPlayer(peer) == null) _session.Players[peer] = new TCAMultiplayer.Core.Player();
            var source = new DamageSource(amount, 1, 0, 0, target, null, new Vector3(), causedByWeapon, weapon);
            if (!ApplyNativeDamage(Primary, source, false)) return false;
            Primary.ApplyDamageFromImpact(source);
            return true;
        }
        internal bool ReceiptAcceptCurrentBaseline()
        { InvalidateRepairView(DamageRecord); return ReceiptApply(); }
    }
}

public static class OwnerRepairReceiptFixture
{
    private static int assertions;
    private static void Require(bool condition, string message)
    { assertions++; if (!condition) throw new InvalidOperationException(message); }
    private static string Hash(byte[] payload)
    { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", ""); }
    private static NativeWorldReplication Host(int hull = 100, int wing = 100)
    {
        var host = new NativeWorldReplication(); host.ReceiptSetup(hull, wing);
        Require(host.Session.IsHost && host.Actor.Owner == host.Session.LocalPeerId, "Not the local host owner");
        Require(host.ReceiptApply(0) && host.ReceiptVerified, "Initial damage receipt was not verified");
        host.Flush(); host.Connection.Sent.Clear();
        return host;
    }
    private static void Restore(NativeWorldReplication host, int factoryHull = 100, int factoryWing = 100)
    {
        var oldRoot = host.Candidate;
        host.ReceiptReplaceRoot(factoryHull, factoryWing);
        Require(!ReferenceEquals(oldRoot, host.Candidate) && oldRoot == null && host.Candidate != null,
            "Replacement did not retire the old native wrapper");
        Require(host.ReceiptPending && !host.ReceiptVerified, "Replacement was accepted before native readback");
        Time.frameCount++;
        Require(host.ReceiptApply() && host.ReceiptVerified, "Canonical damage was not applied and verified");
        Require(host.ReceiptPending, "Damage application prematurely released factory capture");
        Require(host.ReceiptFinish() && !host.ReceiptPending, "Completion did not release the actual body guard");
    }
    private static void SameIdentity(NativeWorldReplication host, WorldRecord actor, WorldRecord damage, ulong highWater)
    {
        Require(ReferenceEquals(host.World.Objects[actor.Id], actor), "Repair changed the canonical actor");
        var actual = host.DamageRecord;
        Require(actual.Id == damage.Id && actual.Scope.Equals(damage.Scope) && actual.Kind == damage.Kind
            && actual.Owner == damage.Owner && actual.Life == damage.Life && actual.Archetype == damage.Archetype,
            "Repair changed damage identity/scope/life");
        Require(host.ReceiptRecordId == damage.Id && host.World.Inventory().HighWater == highWater
            && host.World.Objects.Count == 2, "Repair allocated another canonical record");
        Require(host.Session.GetLocalPlayer().LifeId == actor.Life && host.Session.GetLocalPlayer().IsAlive
            && !host.Session.GetLocalPlayer().IsAwaitingRespawn && host.Deaths == 0, "Repair changed live-life state");
    }
    private static void UnchangedCapture(bool fullHealth)
    {
        var host = fullHealth ? Host() : Host(31, 64);
        var actor = host.Actor; var before = host.DamageRecord; var highWater = host.World.Inventory().HighWater;
        Require(host.Snapshot.Attacker == 0 && host.Snapshot.AttackerPeer == 0 && host.Snapshot.Weapon == "",
            "Unattributed healthy/damaged baseline invented attribution");
        string hash = Hash(before.Payload); int changes = 0;
        host.World.Changed += record => { if (record.Kind == WorldObjectKind.Damage) changes++; };
        Restore(host);
        Require(host.Primary.HitPoints == (fullHealth ? 100 : 31) && host.Sibling.HitPoints == (fullHealth ? 100 : 64),
            "Factory HP survived canonical damage application");
        for (int frame = 0; frame < 5; frame++) { Time.frameCount++; host.Periodic(); }
        host.Flush();
        SameIdentity(host, actor, before, highWater);
        Console.WriteLine($"MEASURE {(fullHealth ? "healthy" : "damaged")} id={before.Id}->{host.DamageRecord.Id} version={before.Version}->{host.DamageRecord.Version} "
            + $"hash={hash}->{Hash(host.DamageRecord.Payload)} receipt={host.ReceiptVersion} verified={host.ReceiptVerified} changed={changes} factory={host.ReceiptFactoryCalls}");
        Require(before.Payload.SequenceEqual(host.DamageRecord.Payload) && hash == Hash(host.DamageRecord.Payload), "Identical repair changed payload bytes/hash");
        Require(host.DamageRecord.Version == before.Version && ReferenceEquals(host.DamageRecord, before)
            && changes == 0, "Identical post-repair capture republished canonical damage");
        Require(host.ReceiptVerified && host.ReceiptVersion == before.Version, "Verified host receipt no longer matches canonical damage");
        Require(!host.Connection.Sent.Any(frame => WorldCodec.ReadRecord(frame.Data)?.Kind == WorldObjectKind.Damage),
            "Identical repair queued redundant damage delivery");
    }
    private static NativeWorldReplication AttributedHost()
    {
        var host = Host();
        Require(host.ReceiptNativeHit(11, 90, 2, "first-weapon"), "Baseline native weapon hit was rejected");
        host.Periodic();
        Require(host.Primary.HitPoints == 89 && host.Snapshot.Attacker == 90 && host.Snapshot.AttackerPeer == 2
            && host.Snapshot.Weapon == "first-weapon" && !host.Primary.IsDestroyed, "Nonfatal attributed baseline was not captured");
        Require(host.ReceiptAcceptCurrentBaseline() && host.ReceiptVerified, "Attributed baseline receipt was not established");
        host.Flush(); host.Connection.Sent.Clear();
        return host;
    }
    public static int Main()
    {
        var cases = new Dictionary<string, Action>
        {
            ["OwnerRepair_HealthyReplacementRetainsVersionHashAndReceipt"] = () => UnchangedCapture(true),
            ["OwnerRepair_DamagedReplacementRetainsVersionHashAndReceipt"] = () => UnchangedCapture(false),
            ["OwnerRepair_AttributedReplacementRetainsVersionHashReceiptWithoutHitReplay"] = () => {
                var host = AttributedHost(); var before = host.DamageRecord; var actor = host.Actor;
                var highWater = host.World.Inventory().HighWater; int confirmed = 0, changes = 0;
                host.LocalDamageConfirmed += (peer, weapon) => confirmed++;
                host.World.Changed += r => { if (r.Kind == WorldObjectKind.Damage) changes++; };
                Restore(host);
                Require(host.Primary.HitPoints == 89 && host.Primary.Impacts == 0 && !host.Primary.MostRecentDamage.IsCausedByWeapon,
                    "Replacement replayed the original native hit instead of restoring HP");
                for (int i = 0; i < 5; i++) { Time.frameCount++; host.Periodic(); }
                host.Flush(); SameIdentity(host, actor, before, highWater);
                Console.WriteLine($"MEASURE attributed id={before.Id}->{host.DamageRecord.Id} version={before.Version}->{host.DamageRecord.Version} "
                    + $"hash={Hash(before.Payload)}->{Hash(host.DamageRecord.Payload)} attacker={host.Snapshot.Attacker}/{host.Snapshot.AttackerPeer}/{host.Snapshot.Weapon} "
                    + $"receipt={host.ReceiptVersion} verified={host.ReceiptVerified} changed={changes} hitReplays={confirmed}");
                Require(host.Snapshot.Attacker == 90 && host.Snapshot.AttackerPeer == 2 && host.Snapshot.Weapon == "first-weapon",
                    "Fresh native defaults erased accepted damage attribution");
                Require(ReferenceEquals(before, host.DamageRecord) && before.Version == host.DamageRecord.Version
                    && Hash(before.Payload) == Hash(host.DamageRecord.Payload) && before.Payload.SequenceEqual(host.DamageRecord.Payload)
                    && changes == 0 && host.ReceiptVerified, "Attributed reconstruction changed canonical bytes/version/receipt");
                Require(confirmed == 0 && !host.Connection.Sent.Any(f => WorldCodec.ReadRecord(f.Data)?.Kind == WorldObjectKind.Damage),
                    "Attributed reconstruction replayed a notification or damage transfer");
            },
            ["OwnerRepair_NewWeaponAfterReplacementReplacesAttributionExactlyOnce"] = () => {
                var host = AttributedHost(); Restore(host); var before = host.DamageRecord; int changes = 0, confirmed = 0;
                host.World.Changed += r => { if (r.Kind == WorldObjectKind.Damage) changes++; };
                host.LocalDamageConfirmed += (peer, weapon) => { Require(peer == 3 && weapon == "second-weapon", "New hit notification kept stale attribution"); confirmed++; };
                Require(host.ReceiptNativeHit(7, 91, 3, "second-weapon"), "New native weapon hit was rejected");
                host.Periodic(); var hit = host.DamageRecord;
                for (int i = 0; i < 5; i++) { Time.frameCount++; host.Periodic(); }
                host.Flush();
                Require(hit.Id == before.Id && hit.Version == before.Version + 1 && !hit.Payload.SequenceEqual(before.Payload)
                    && Hash(hit.Payload) != Hash(before.Payload) && host.Primary.HitPoints == 82 && host.Primary.Impacts == 1,
                    "New weapon hit did not update HP and version exactly once");
                Require(host.Snapshot.Attacker == 91 && host.Snapshot.AttackerPeer == 3 && host.Snapshot.Weapon == "second-weapon",
                    "New native weapon hit did not replace accepted attribution");
                Require(ReferenceEquals(hit, host.DamageRecord) && changes == 1 && confirmed == 1,
                    "Repeated capture changed the new hit or replayed its notification");
                var frames = host.Connection.Sent.Where(f => WorldCodec.ReadRecord(f.Data)?.Kind == WorldObjectKind.Damage).ToArray();
                Require(frames.Length == 1 && frames[0].Reliable, "New weapon damage was not delivered exactly once reliably");
            },
            ["OwnerRepair_NonweaponAfterReplacementRetainsAcceptedAttribution"] = () => {
                var host = AttributedHost(); Restore(host); var before = host.DamageRecord; int changes = 0;
                host.World.Changed += r => { if (r.Kind == WorldObjectKind.Damage) changes++; };
                Require(host.ReceiptNativeHit(5, 92, 3, "terrain", false) && !host.Primary.MostRecentDamage.IsCausedByWeapon,
                    "Nonweapon boundary unexpectedly supplied native weapon history");
                host.Periodic(); var changed = host.DamageRecord; host.Periodic();
                Require(changed.Id == before.Id && changed.Version == before.Version + 1 && host.Primary.HitPoints == 84
                    && host.Snapshot.Parts.Single(p => p.Key.StartsWith("hull")).Hp == 84, "Nonweapon HP change was lost");
                Require(host.Snapshot.Attacker == 90 && host.Snapshot.AttackerPeer == 2 && host.Snapshot.Weapon == "first-weapon",
                    "Nonweapon hit erased the accepted weapon history after reconstruction");
                Require(ReferenceEquals(changed, host.DamageRecord) && changes == 1, "Repeated nonweapon capture republished damage");
            },
            ["OwnerRepair_AttributedTerminalPreservesDamageReasonAndDeathDedupe"] = () => {
                var host = AttributedHost(); Restore(host); var before = host.DamageRecord;
                host.Candidate.SetFixtureReason(3); host.Terminal(); var ended = host.DamageRecord;
                Require(ended.Id == before.Id && ended.Version == before.Version + 1
                    && host.Snapshot.Parts.Single(p => p.Key.StartsWith("hull")).Destroyed
                    && host.Snapshot.Parts.Single(p => p.Key.StartsWith("hull")).Hp == -23
                    && host.Snapshot.AircraftDestructionReason == 3, "Terminal damage/reason changed during attributed reconstruction");
                Require(host.Snapshot.Attacker == 90 && host.Snapshot.AttackerPeer == 2 && host.Snapshot.Weapon == "first-weapon",
                    "Terminal capture lost accepted attribution from the replaced body");
                host.Callback(host.Primary); host.Periodic();
                Require(ReferenceEquals(ended, host.DamageRecord) && host.Deaths == 1 && host.LastLoss.KillerId == 2
                    && host.LastLoss.WeaponName == "first-weapon", "Terminal repeat changed attribution or duplicated player loss");
            },
            ["OwnerRepair_AttributedStaleSessionMatchLifeCannotPublish"] = () => {
                for (int stale = 0; stale < 3; stale++) {
                    var host = AttributedHost(); Restore(host); var before = host.DamageRecord; string hash = Hash(before.Payload);
                    if (stale == 0) host.ChangeSession();
                    else if (stale == 1) host.ChangeMatch();
                    else host.Session.GetLocalPlayer().LifeId++;
                    host.Terminal();
                    Require(ReferenceEquals(before, host.DamageRecord) && hash == Hash(host.DamageRecord.Payload)
                        && host.Deaths == 0 && host.Snapshot.Attacker == 90 && host.Snapshot.AttackerPeer == 2
                        && host.Snapshot.Weapon == "first-weapon", "Stale attributed terminal callback changed the canonical baseline");
                }
            },
            ["OwnerRepair_RealSubsequentDamagePublishesExactlyOnce"] = () => {
                var host = Host(); Restore(host); host.Periodic(); host.Flush(); host.Connection.Sent.Clear();
                var before = host.DamageRecord; int changes = 0;
                host.World.Changed += r => { if (r.Kind == WorldObjectKind.Damage) changes++; };
                host.Primary.HitPoints -= 17; host.Periodic(); host.Periodic(); host.Flush();
                Require(host.DamageRecord.Id == before.Id && host.DamageRecord.Version == before.Version + 1 && changes == 1,
                    "Real damage was lost or published more than once");
                Require(!before.Payload.SequenceEqual(host.DamageRecord.Payload) && Hash(before.Payload) != Hash(host.DamageRecord.Payload)
                    && host.Snapshot.Parts.Single(p => p.Key.StartsWith("hull")).Hp == 83, "Real damage payload was not updated");
                var frames = host.Connection.Sent.Where(f => WorldCodec.ReadRecord(f.Data)?.Kind == WorldObjectKind.Damage).ToArray();
                Require(frames.Length == 1 && frames[0].Reliable, "Real damage was not sent exactly once reliably");
            },
            ["OwnerRepair_RestorePendingBlocksFactoryDefaultsUntilReadback"] = () => {
                var host = Host(31, 64); var before = host.DamageRecord;
                host.ReceiptReplaceRoot();
                for (int i = 0; i < 5; i++) { Time.frameCount++; host.Periodic(); }
                Require(host.ReceiptPending && !host.ReceiptVerified && ReferenceEquals(before, host.DamageRecord)
                    && host.Primary.HitPoints == 100 && host.Sibling.HitPoints == 100, "Factory defaults overwrote saved canonical damage");
                Require(host.ReceiptApply() && host.Primary.HitPoints == 31 && host.Sibling.HitPoints == 64,
                    "Real adapter did not restore factory HP");
                Require(host.ReceiptPending && host.ReceiptVerified, "Readback bypassed the pending completion boundary");
                host.Periodic(); Require(ReferenceEquals(before, host.DamageRecord), "Capture ran before completion");
                Require(host.ReceiptFinish() && !host.ReceiptPending, "Actual completion kept the body blocked");
            },
            ["OwnerRepair_CreationFrameCannotVerifyOrCaptureFactoryDefaults"] = () => {
                var host = Host(31, 64); var before = host.DamageRecord;
                host.ReceiptReplaceRoot();
                Require(!host.ReceiptApply() && !host.ReceiptVerified, "New root verified before native initialization frame");
                host.Periodic(); Require(ReferenceEquals(before, host.DamageRecord), "New-root capture changed damage");
                Time.frameCount++;
                Require(host.ReceiptApply(2) && host.ReceiptVerified, "Initialized root could not complete real readback");
            },
            ["OwnerRepair_RebindingIntactRootKeepsBodyAndReceipt"] = () => {
                var host = Host(); var body = host.ReceiptBody; var before = host.DamageRecord;
                host.ReceiptBindAgain(); host.Periodic();
                Require(ReferenceEquals(body, host.ReceiptBody) && ReferenceEquals(before, host.DamageRecord)
                    && !host.ReceiptPending && host.ReceiptVerified, "Intact binding invalidated healthy state");
            },
            ["OwnerRepair_RetiredBodyCallbackCannotPublishOrKillReplacement"] = () => {
                var host = Host(); var oldPrimary = host.Primary;
                Restore(host); var before = host.DamageRecord;
                oldPrimary.IsDestroyed = true; oldPrimary.HitPoints = -500; host.Callback(oldPrimary);
                Require(ReferenceEquals(before, host.DamageRecord) && host.Deaths == 0 && !host.Primary.IsDestroyed,
                    "Retired primary callback changed the repaired life");
                Require(host.ReceiptPartIndexCount == 2 && host.ReceiptWingIndexCount == 1, "Old damage bindings leaked into replacement");
            },
            ["OwnerRepair_RecentAttackerSurvivesReplacement"] = () => {
                var host = Host(); var source = new DamageSource(3, 1, 0, 0, new Target(), null, new Vector3(), true, "retained-gun");
                Require(host.ReceiptAuthorizeHit(source), "Host rejected the preceding authorized hit");
                Restore(host); host.Terminal();
                Require(host.Deaths == 1 && host.LastLoss.KillerId == 2 && host.LastLoss.WeaponName == "retained-gun",
                    "Root replacement erased recent attacker attribution");
            },
            ["OwnerRepair_SubsequentDamageLossInventoryRepairReorderDuplicate"] = () => {
                var host = Host(); Restore(host); host.Periodic();
                var old = host.DamageRecord;
                var client = new NativeWorldReplication(false); client.AcceptActor(host.Actor); client.SetupNative(true); client.Receive(old);
                Require(host.Session.LocalPeerId == 1 && client.Session.LocalPeerId == 2 && host.Actor.Owner == 1,
                    "Repair transport requires distinct host and client identities");
                Require(client.Apply(client.DamageRecord) && client.Primary.HitPoints == 100, "Client did not apply the prior baseline");
                host.Primary.HitPoints = 19; host.Periodic(); host.Flush(); host.Connection.Sent.Clear();
                Require(client.DamageRecord.Version == old.Version && client.Primary.HitPoints == 100,
                    "Lost update reached the client before inventory repair");
                client.Connection.Router.Receive(1, WorldCodec.Inventory(host.World.Inventory()));
                var requests = client.Connection.Sent.Where(f => f.Data[0] == (byte)PacketType.WorldRepairRequest).ToArray();
                Require(requests.Length > 0 && requests.All(f => f.Peer == host.Session.LocalPeerId && f.Reliable),
                    "Lost post-repair damage did not request reliable repair from the host");
                foreach (var request in requests) host.Connection.Router.Receive(client.Session.LocalPeerId, request.Data);
                host.Flush();
                var responses = host.Connection.Sent.Where(f => WorldCodec.ReadRecord(f.Data)?.Id == host.DamageRecord.Id).ToArray();
                Require(responses.Length == 1 && responses[0].Peer == client.Session.LocalPeerId && responses[0].Reliable
                    && WorldCodec.ReadRecord(responses[0].Data).Version == host.DamageRecord.Version,
                    "Host did not send the matching reliable damage repair response");
                foreach (var frame in responses)
                    client.Connection.Router.Receive(1, frame.Data);
                Require(client.DamageRecord.Version == host.DamageRecord.Version && client.Apply(client.DamageRecord)
                    && client.Primary.HitPoints == 19 && client.Primary.Impacts == 0,
                    "Inventory repair alone did not apply post-repair damage");
                var repaired = client.DamageRecord; int replaysAccepted = 0;
                client.World.Changed += record => replaysAccepted++;
                client.Receive(old);
                Require(ReferenceEquals(client.DamageRecord, repaired) && client.Apply(repaired)
                    && client.Primary.HitPoints == 19 && client.Primary.Impacts == 0 && replaysAccepted == 0,
                    "Reordered stale damage changed the repaired state");
                client.Receive(host.DamageRecord);
                Require(ReferenceEquals(client.DamageRecord, repaired) && client.Apply(repaired)
                    && client.Primary.HitPoints == 19 && client.Primary.Impacts == 0 && replaysAccepted == 0,
                    "Duplicate damage changed the repaired state");
            }
        };
        int failed = 0;
        foreach (var test in cases)
        {
            Component.DestroyedHierarchyCalls = 0;
            try { test.Value(); Require(Component.DestroyedHierarchyCalls == 0, "Destroyed native hierarchy queried"); Console.WriteLine("PASS " + test.Key); }
            catch (Exception error) { failed++; Console.WriteLine("FAIL " + test.Key + ": " + error.Message); }
        }
        Console.WriteLine($"Owner repair receipt: {cases.Count - failed} passed; {failed} failed; {cases.Count} cases; {assertions} assertions.");
        // Existing test bodies are unchanged; all run against the same frozen
        // production inputs and add loss/reorder, stale-life, rearm and terminal coverage.
        int retained = CampaignTerminalCaptureFixture.Main();
        Console.WriteLine("Owner fixture boundary: actual bind/capture/damage readback/shared receipt; factory, owner admission and scheduler are bounded doubles. No native game or shared build.");
        return failed == 0 && retained == 0 ? 0 : 1;
    }
}
#endif
