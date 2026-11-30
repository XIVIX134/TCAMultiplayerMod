// Compiled by TerminalDamageCaptureFixture.ps1 alongside the full production
// damage adapter and the unmodified production VFX receiver. Native calls are
// bounded doubles; these checks do not claim a Unity runtime result.
#if TERMINAL_DAMAGE_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Combat
{
    internal sealed partial class ExplosionSyncSystem
    {
        private const string Tag = "FIXTURE";
        private readonly GameSession _session;
        private readonly RemoteAircraftManager _remoteManager;
        private readonly Origin _originService = new Origin();
        internal ExplosionSyncSystem(NativeWorldReplication replica)
        { _session = replica.Session; _remoteManager = replica.Remotes; }
        internal void Receive(ulong sender, AircraftDestructionVfxPacket packet)
            => HandleAircraftDestructionVfxRaw(sender, PacketSerializer.Serialize(PacketType.AircraftDestructionVfx,
                PacketSerializer.SerializeAircraftDestructionVfx(packet)));
    }
}

internal static class CanonicalExplosionPresentationTests
{
    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
    private static NativeWorldReplication Host()
    { var host = new NativeWorldReplication(); host.Setup(); host.Periodic(); return host; }
    private static NativeWorldReplication Client(NativeWorldReplication host, bool owner = false)
    {
        var client = new NativeWorldReplication(false); client.AcceptActor(host.Actor); client.SetupNative(true);
        if (!owner) client.Session.LocalPeerId = 3;
        return client;
    }
    private static AircraftDestructionVfxPacket Vfx(byte reason)
        => new AircraftDestructionVfxPacket { SessionId = 42, MatchId = 9, LifeId = 7, VictimId = 2, DestructionReason = reason };
    private static WorldRecord WithPayload(WorldRecord record, WorldDamageState state)
        => new WorldRecord(record.Scope, record.Id, record.Version, record.Kind, record.Owner, record.Life, record.Archetype, state.Serialize());

    internal static void AddCases(IDictionary<string, Action> cases)
    {
        cases.Add("TerminalReason_AllNativeValuesSurviveFakeNullCapture", () => {
            for (byte reason = 0; reason <= 3; reason++)
            {
                var host = Host(); host.Candidate.SetFixtureReason(reason); host.Terminal();
                Require(host.Snapshot.AircraftDestructionReason == reason, "Lost terminal reason " + reason);
                Require(UnityEngine.Component.DestroyedHierarchyCalls == 0, "Capture touched vanished hierarchy");
            }
        });
        cases.Add("TerminalReason_PeriodicPreservesVerifiedReason", () => {
            var host = Host(); host.Candidate.SetFixtureReason(3); host.Terminal(false);
            host.Candidate.SetFixtureReason(0); host.Sibling.HitPoints--;
            host.Periodic();
            Require(host.Snapshot.AircraftDestructionReason == 3, "Periodic capture replaced verified Water reason");
        });
        cases.Add("TerminalReason_CriticalEjectionAndMissingRootDoNotInventReason", () => {
            var host = Host(); host.Candidate.SetFixtureReason(3); host.Candidate.IsCriticallyDamaged = true;
            host.Periodic(); host.Eject(); host.Periodic();
            Require(host.Snapshot.AircraftDestructionReason == 255 && !host.Primary.IsDestroyed, "Nonterminal phase got terminal reason");
            host.Candidate.NativeDestroyed = true; host.Periodic();
            Require(host.Snapshot.AircraftDestructionReason == 255, "Missing root invented terminal reason");
        });
        cases.Add("CanonicalFinalDeath_QueuesDamageWithoutFinalVfx", () => {
            var host = Host(); host.Terminal(); host.Flush();
            Require(host.Deaths == 1, "Final loss notification changed");
            Require(host.Connection.Sent.Any(f => WorldCodec.ReadRecord(f.Data)?.Kind == WorldObjectKind.Damage), "No canonical terminal damage");
            Require(!host.Connection.Sent.Any(f => f.Data[0] == (byte)PacketType.AircraftDestructionVfx), "Canonical final death broadcast redundant VFX");
        });
        cases.Add("CanonicalOwnerDamage_AllReasonsBeforeOneLethalImpact", () => {
            for (byte reason = 0; reason <= 3; reason++)
            {
                var host = Host(); host.Candidate.SetFixtureReason(reason); host.Terminal();
                var owner = Client(host, true); owner.Candidate.SetFixtureReason((byte)((reason + 1) % 4));
                owner.Primary.IsInvincible = true; owner.Primary.DifficultyMultiplier = 0;
                Require(owner.Apply(host.DamageRecord), "Owner damage not applied");
                owner.Apply(host.DamageRecord);
                Require(owner.Primary.Impacts == 1 && owner.Candidate.DestroyRequests == 1, "Repeated owner native destruction");
                Require((byte)owner.Candidate.LastExplosionReason == reason, "Reason was not set before native destruction");
                Require(owner.Primary.IsInvincible && owner.Primary.DifficultyMultiplier == 0, "Damage settings not restored");
            }
        });
        foreach (bool damageFirst in new[] { false, true })
        {
            bool first = damageFirst;
            cases.Add("ObserverSameFrame_" + (first ? "DamageThenVfx" : "VfxThenDamage") + "_OneNativeFinal", () => {
                for (byte reason = 0; reason <= 3; reason++)
                {
                    var host = Host(); host.Candidate.SetFixtureReason(reason); host.Terminal();
                    var client = Client(host); var vfx = new ExplosionSyncSystem(client);
                    if (first) client.Apply(host.DamageRecord);
                    vfx.Receive(1, Vfx(reason));
                    if (!first) client.Apply(host.DamageRecord);
                    Require(client.Candidate.DestroyRequests == 1, "Same-frame native destruction requests="
                        + client.Candidate.DestroyRequests + "; expected 1; reason=" + reason);
                    vfx.Receive(1, Vfx(reason)); client.Apply(host.DamageRecord);
                    Require(client.Candidate.DestroyRequests == 1 && client.Primary.Impacts == 1, "More than one native final destruction, reason=" + reason);
                    Require((byte)client.Candidate.LastExplosionReason == reason, "Observer final reason differs");
                    Require(client.Remotes.Presentations == 0, "Legacy final VFX reached native presentation");
                }
            });
        }
        cases.Add("UnifiedVfx_AllFinalCriticalAndUnknownReasonsIgnored", () => {
            for (int reason = 0; reason < 256; reason++)
            {
                if (reason == AircraftDestructionVfxPacket.ReasonPilotsEjected) continue;
                var client = Client(Host()); new ExplosionSyncSystem(client).Receive(1, Vfx((byte)reason));
                Require(client.Remotes.Presentations == 0 && client.Candidate.DestroyRequests == 0
                    && !client.Candidate.IsCriticallyDamaged, "Non-ejection VFX accepted: " + reason);
            }
        });
        cases.Add("EjectionThenCanonicalHullFinal_PresentationAndLossOnce", () => {
            var host = Host(); var client = Client(host); host.Eject();
            var ejections = host.Connection.Sent.Where(f => f.Data[0] == (byte)PacketType.AircraftDestructionVfx).ToArray();
            Require(ejections.Length == 1, "Ejection presentation missing or repeated");
            var packet = PacketSerializer.DeserializeAircraftDestructionVfx(PacketSerializer.Deserialize(ejections[0].Data).Item2);
            new ExplosionSyncSystem(client).Receive(1, packet);
            Require(client.Candidate.Ejections == 1 && client.Candidate.DestroyRequests == 0 && client.Primary.Impacts == 0
                && client.Deaths == 0 && host.Primary.Impacts == 0, "Ejection itself caused terminal damage/death");
            host.Candidate.SetFixtureReason(2); host.Terminal(); host.Callback(host.Primary);
            Require(host.Deaths == 1 && DeathReportPacket.IsEjectionReason(host.LastLoss.Reason)
                && host.Snapshot.AircraftDestructionReason == 2, "Ejected hull terminal capture lost or ejection replaced by a death report");
            client.Apply(host.DamageRecord); client.Apply(host.DamageRecord);
            Require(client.Candidate.DestroyRequests == 1 && (byte)client.Candidate.LastExplosionReason == 2, "Ejected hull final native reason/count wrong");
            Require(host.Connection.Sent.Count(f => f.Data[0] == (byte)PacketType.AircraftDestructionVfx) == 1, "Ejected hull sent final VFX too");
        });
        cases.Add("EjectionPresentation_RejectsWrongHostScopeLifeAndOwner", () => {
            var guards = new Action<NativeWorldReplication, AircraftDestructionVfxPacket>[] {
                (r,p) => r.Session.IsHost = true,
                (r,p) => p.SessionId = 0,
                (r,p) => p.SessionId++,
                (r,p) => p.MatchId++,
                (r,p) => p.LifeId = 0,
                (r,p) => p.LifeId--,
                (r,p) => p.LifeId++,
                (r,p) => p.VictimId = 99,
                (r,p) => r.Session.LocalPeerId = 2
            };
            foreach (var change in guards)
            {
                var client = Client(Host()); var packet = Vfx(4); change(client, packet);
                new ExplosionSyncSystem(client).Receive(1, packet);
                Require(client.Remotes.Presentations == 0, "Scoped ejection guard bypassed");
            }
            foreach (ulong sender in new ulong[] { 0, 2, 3, 99 })
            {
                var client = Client(Host()); new ExplosionSyncSystem(client).Receive(sender, Vfx(4));
                Require(client.Remotes.Presentations == 0, "Non-host sender accepted");
            }
        });
        cases.Add("DelayedEjectionAfterCanonicalFinal_DoesNotTouchDestroyedHull", () => {
            var host = Host(); host.Candidate.SetFixtureReason(3); host.Terminal();
            var client = Client(host); client.Apply(host.DamageRecord);
            // Keep the native object present until the end of the frame, as in
            // the same-frame final VFX race. Its primary is already terminal.
            new ExplosionSyncSystem(client).Receive(1, Vfx(4));
            Require(client.Remotes.Presentations == 0 && client.Candidate.Ejections == 0
                && client.Candidate.DestroyRequests == 1, "Delayed ejection touched a destroyed hull");
        });
        cases.Add("ReasonWithoutTerminalPrimary_CannotDestroyOrChangeAircraft", () => {
            var host = Host(); var state = host.Snapshot; state.AircraftDestructionReason = 3;
            var client = Client(host); client.Apply(WithPayload(host.DamageRecord, state));
            Require(client.Candidate.DestroyRequests == 0 && client.Primary.Impacts == 0 && (byte)client.Candidate.DestroyedBy == 0,
                "Reason alone affected living aircraft");
            var hull = state.Parts.Single(p => p.Key.StartsWith("hull")); hull.Destroyed = true; hull.Detached = true;
            client.Apply(WithPayload(host.DamageRecord, state));
            Require(client.Candidate.DestroyRequests == 0 && (byte)client.Candidate.DestroyedBy == 0, "Detached primary reason caused final destruction");
        });
        cases.Add("TerminalReason_PrecedingSiblingMirrorDestroysPrimaryWithCanonicalReason", () => {
            var host = Host(); host.Candidate.SetFixtureReason(3); host.Terminal();
            var state = host.Snapshot;
            var hull = state.Parts.Single(p => p.Key.StartsWith("hull"));
            var wing = state.Parts.Single(p => p.Key.StartsWith("wing")); wing.Destroyed = true; wing.Hp = -1;
            state.Parts = new[] { wing, hull }; // native hierarchy/order may put a mirrored part first
            var client = Client(host); client.Sibling.MirrorTarget = client.Primary;
            client.Apply(WithPayload(host.DamageRecord, state));
            Require(client.Sibling.Impacts == 1 && client.Primary.Impacts == 1 && client.Candidate.DestroyRequests == 1,
                "Sibling mirror did not own the first primary death or destruction repeated");
            Require((byte)client.Candidate.LastExplosionReason == 3, "Sibling mirror destroyed primary before canonical Water reason was installed");
        });
        cases.Add("SentinelTerminalPrimary_UsesNativeDefaultWithoutOverwriting", () => {
            var host = Host(); host.Terminal(); var state = host.Snapshot; state.AircraftDestructionReason = 255;
            var client = Client(host); client.Candidate.SetFixtureReason(2); client.Apply(WithPayload(host.DamageRecord, state));
            Require(client.Candidate.DestroyRequests == 1 && (byte)client.Candidate.LastExplosionReason == 2, "Sentinel overwrote native reason or prevented primary destruction");
        });
        cases.Add("ReasonSnapshot_WrongActorOwnerOrLifeCannotChangeReplacement", () => {
            var host = Host(); host.Candidate.SetFixtureReason(3); host.Terminal();
            foreach (bool wrongLife in new[] { false, true })
            {
                var client = Client(host);
                var record = new WorldRecord(host.Scope, host.DamageRecord.Id, 2, WorldObjectKind.Damage,
                    wrongLife ? 2UL : 1UL, wrongLife ? 8U : 7U, "F-16", host.DamageRecord.Payload);
                Require(!client.Apply(record) && client.Primary.Impacts == 0 && (byte)client.Candidate.DestroyedBy == 0,
                    "Mismatched identity applied terminal reason");
            }
        });
        cases.Add("TerminalReason_InventoryRepairReorderAndDuplicateKeepOneWaterFinal", () => {
            var host = Host(); var old = host.DamageRecord; var client = Client(host); client.Receive(old);
            host.Candidate.SetFixtureReason(3); host.Terminal(); host.Flush();
            // Suppress every proactive final state; recover through production
            // inventory/request/record handlers, with old state reordered after it.
            client.Connection.Router.Receive(1, WorldCodec.Inventory(host.World.Inventory()));
            var requests = client.Connection.Sent.Where(f => f.Data[0] == (byte)PacketType.WorldRepairRequest).ToArray();
            Require(requests.Length > 0, "Suppressed terminal state did not request repair");
            host.Connection.Sent.Clear();
            foreach (var request in requests) host.Connection.Router.Receive(2, request.Data);
            host.Flush();
            foreach (var frame in host.Connection.Sent.Where(f => f.Data[0] == (byte)PacketType.WorldState))
                client.Connection.Router.Receive(1, frame.Data);
            client.Receive(old);
            var restored = client.World.Objects[host.DamageRecord.Id];
            Require(WorldDamageState.Deserialize(restored.Payload).AircraftDestructionReason == 3, "Canonical repair lost Water reason");
            client.Apply(restored); client.Receive(host.DamageRecord); client.Apply(restored);
            Require(client.Candidate.DestroyRequests == 1 && (byte)client.Candidate.LastExplosionReason == 3,
                "Repaired native final was repeated or used wrong reason");
        });
    }
}
#endif
