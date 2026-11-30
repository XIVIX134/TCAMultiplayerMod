// The complete production damage adapter runs with the existing explicitly
// doubled native boundary. AircraftDamageConsistencyFixture.ps1 copies it to C:.
#if TERMINAL_DAMAGE_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private static void MarkNativeMismatch(View view) { }
        private View _consistencyView;
        internal bool ApplyRepeated(WorldRecord record)
        {
            if (_consistencyView == null) _consistencyView = new View { Record = record };
            _consistencyView.Record = record;
            return ApplyDamageState(_consistencyView);
        }
        internal uint Receipt => _consistencyView?.AppliedVersion ?? 0;
        internal bool CurrentRootBound => ReferenceEquals(_damageBodies[Actor.Id].Root, Candidate);
        internal ulong BoundRecordId => _damageBodies[Actor.Id].RecordId;
        internal bool BoundRestorePending => _damageBodies[Actor.Id].RestorePending;
        internal void CampaignIdentity(WorldObjectKind kind)
        {
            var replacement = new WorldRecord(Actor.Scope, Actor.Id, Actor.Version + 1, kind, Actor.Owner, Actor.Life, Actor.Archetype, Actor.Payload);
            // Fixture identity is created before delivery; production acceptance
            // does not permit mutating an existing world's object kind.
            var objects = (IDictionary<ulong, WorldRecord>)typeof(ReplicatedWorld).GetField("_objects", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(World);
            objects[Actor.Id] = replacement; Actor = replacement;
        }
        internal void CountCampaignRebuilds(Action requested)
        {
            var callback = typeof(NativeWorldReplication).GetField("RebuildLivingCampaignBody", BindingFlags.Instance | BindingFlags.NonPublic);
            callback?.SetValue(this, new Func<WorldRecord, bool>(r => { requested(); return true; }));
        }
    }
}

public static class AircraftDamageConsistencyFixtureTests
{
    private static void Require(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
    private static NativeWorldReplication Host()
    { var r = new NativeWorldReplication(); r.Setup(); r.Periodic(); return r; }
    private static NativeWorldReplication Client(NativeWorldReplication host, bool owner = true)
    {
        var r = new NativeWorldReplication(false); r.AcceptActor(host.Actor); r.SetupNative(true);
        if (!owner) r.Session.LocalPeerId = 3;
        return r;
    }
    public static int Main()
    {
        int failed = TerminalDamageCaptureTests.Main();
        var tests = new Dictionary<string, Action> {
            ["SameVersionLivingInverseDestroyedFlagCannotVerify"] = () => {
                var host = Host(); var client = Client(host);
                Require(client.ApplyRepeated(host.DamageRecord), "initial application failed");
                client.Primary.IsDestroyed = true;
                Require(!client.ApplyRepeated(host.DamageRecord), "HP-only inverse repair was acknowledged");
                Require(client.Primary.Impacts == 0, "repair killed a living owner");
            },
            ["RefusedLethalMutationDoesNotStampSuccess"] = () => {
                var host = Host(); host.Terminal(); var client = Client(host);
                client.Primary.RefuseImpact = true;
                Require(!client.ApplyRepeated(host.DamageRecord), "void damage call mistaken for application");
                Require(client.Receipt == 0 && !client.Primary.IsDestroyed, "failed mutation stamped applied");
                client.Primary.RefuseImpact = false;
                Require(client.ApplyRepeated(host.DamageRecord), "retry did not converge after refusal cleared");
            },
            ["CampaignMissingRequiredPartCannotVerify"] = () => {
                var host = Host(); var client = Client(host, false); client.CampaignIdentity(WorldObjectKind.CampaignAircraft);
                Require(client.ApplyRepeated(host.DamageRecord), "initial application failed");
                int requests = 0; client.CountCampaignRebuilds(() => requests++); client.LoseCachedSibling();
                Require(!client.ApplyRepeated(host.DamageRecord), "missing campaign damage part was ignored");
                Require(requests == 1, "no living campaign reconstruction request");
                Require(client.World.Objects.ContainsKey(client.Actor.Id), "repair tombstoned a living entity");
            },
            ["CampaignInverseDestroyedFlagRequestsRebuild"] = () => {
                var host = Host(); var client = Client(host, false); client.CampaignIdentity(WorldObjectKind.Vehicle);
                client.Primary.IsDestroyed = true; int requests = 0; client.CountCampaignRebuilds(() => requests++);
                Require(!client.ApplyRepeated(host.DamageRecord) && requests == 1, "inverse vehicle damage was marked repaired without reconstruction");
            },
            ["SameVersionHpDriftRepairsWithoutRepeatedDamageNotification"] = () => {
                var host = Host(); var client = Client(host); var state = host.Snapshot;
                state.Attacker = 90; state.AttackerPeer = 1; state.Weapon = "test";
                var record = new WorldRecord(host.DamageRecord.Scope, host.DamageRecord.Id, host.DamageRecord.Version,
                    WorldObjectKind.Damage, 2, 7, "F-16", state.Serialize());
                int events = 0; client.LocalDamageConfirmed += (p, w) => events++;
                client.Primary.HitPoints = 1;
                Require(client.ApplyRepeated(record), "initial damage correction failed");
                client.Primary.HitPoints = 2;
                Require(client.ApplyRepeated(record) && client.Primary.HitPoints == 31, "same-version HP did not recover");
                Require(events == 1, "same damage notification replayed during consistency repair");
            },
            ["TerminalPrimaryMissingOwnerPartStillDestroysExactlyOnce"] = () => {
                var host = Host(); host.Candidate.SetFixtureReason(3); host.Terminal(); var client = Client(host);
                client.LoseCachedSibling(); client.FixtureWing.NativeDestroyed = true;
                Require(client.ApplyRepeated(host.DamageRecord), "owner terminal bypass blocked");
                Require(client.ApplyRepeated(host.DamageRecord) && client.Primary.Impacts == 1, "terminal mutation repeated");
                Require((byte)client.Candidate.DestroyedBy == 3, "canonical reason lost");
            },
            ["RealTargetReplacementInvalidatesLiveOldDamageRoot"] = () => {
                var host = Host(); var original = host.DamageRecord; host.SetupNative(true);
                Require(host.CurrentRootBound && host.BoundRecordId == original.Id && host.BoundRestorePending, "new native root retained old body or lost canonical restore state");
                Require(host.World.Objects.ContainsKey(original.Id), "native rebind deleted canonical damage");
            },
            ["ClientDamageBindingRetainsItsExactCanonicalRecordIdentity"] = () => {
                var host = Host(); var client = Client(host); Require(client.ApplyRepeated(host.DamageRecord), "apply failed");
                Require(client.BoundRecordId == host.DamageRecord.Id, "client body has no direct active damage record binding");
            }
        };
        foreach (var test in tests)
        {
            try { test.Value(); Console.WriteLine("PASS " + test.Key); }
            catch (Exception error) { failed++; Console.WriteLine("FAIL " + test.Key + ": " + error.Message); }
        }
        Console.WriteLine($"Additional consistency cases: {tests.Count}; aggregate failures: {failed}. Native boundary doubled, no Unity execution.");
        return failed == 0 ? 0 : 1;
    }
}
#endif
