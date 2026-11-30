using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.IO;
using System.Security.Cryptography;
using Falcon.Game2;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using UnityEngine;
using Object = UnityEngine.Object;
using MultiplayerTeam = TCAMultiplayer.Core.MultiplayerTeam;

namespace TCAMP.RuntimeProbe
{
    // TEST ONLY. Parent wires one Execute case to ConsistencyReviewControls(session, command).
    // No production methods below are invoked: Harmony observers only record their real calls.
    public sealed partial class RuntimeProbe
    {
        private sealed class ReviewControlFault
        {
            internal GameSession Session;
            internal ulong SessionId, ObjectId;
            internal uint Match, Life, Epoch, Entity;
            internal string Domain;
            internal Component Component;
            internal GameObject Root;
            internal int ComponentId, RootId;
            internal Radar Radar;
            internal object Dialog, RearmOperation;
            internal object InitialView, InitialViewNative;
            internal object AcceptedRepair, Completion;
            internal int CompletedRepairs;
            internal float Started, ClosedAt = -1;
            internal int OpenFrames, MonitorFrames, MonitorErrors, AcceptedRepairs, Invalidations, FactoryAttempts;
            internal int OpenAcceptedRepairs, OpenInvalidations, OpenFactoryAttempts, OpenBadFrames;
            internal bool MonitorFinished, Restored, Released, DialogIdentityLost;
            internal string MonitorStop;
            internal readonly HashSet<int> InitialAircraft = new HashSet<int>();
            internal readonly HashSet<int> AddedWhileOpen = new HashSet<int>();
            internal readonly List<object> Events = new List<object>();
        }

        private ReviewControlFault _reviewControlFault;
        private bool _reviewControlHooksInstalled;

        private static void RcAssertNativeAssembly()
        {
            const string expected = "5DA3CCAAF1E10502EED0812A20BBE255B2C8B2566672D79193661441A80D9D8B";
            using (var sha = SHA256.Create())
            // BepInEx can load its isolation-patched assembly from bytes (empty
            // Assembly.Location). Validate the exact on-disk input it patched.
            using (var stream = File.OpenRead(Path.Combine(Application.dataPath, "Managed", "Assembly-CSharp.dll")))
                if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") != expected)
                    throw new InvalidOperationException("Review fault requires the exact verified 5DA3 native reference");
        }

        private static object RcRearmOperation()
        {
            var type = typeof(Plugin).Assembly.GetType("TCAMultiplayer.Patches.SortieEndPatch", true);
            return AccessTools.Field(type, "_rearmOperation")?.GetValue(null);
        }

        private static bool RcDialogOpen(ReviewControlFault fault)
        {
            var flight = FlightGame.Instance;
            return flight != null && flight.RearmRefuel != null && flight.RearmRefuel.gameObject.activeInHierarchy
                && ReferenceEquals(flight.RearmRefuel, fault.Dialog)
                && ReferenceEquals(RcRearmOperation(), fault.RearmOperation);
        }

        private static bool RcCapturedDialogVisible(ReviewControlFault fault)
        {
            var dialog = fault.Dialog as Component;
            return dialog != null && dialog.gameObject.activeInHierarchy;
        }

        private bool RcCurrent(ReviewControlFault fault) => fault != null
            && ReferenceEquals(Read(_runner, "_activeSession"), fault.Session)
            && fault.Session.SessionId == fault.SessionId && fault.Session.MatchId == fault.Match;

        private static bool RcAllowAircraftUpdate(UniAircraft __instance)
        {
            var fault = _active?._reviewControlFault;
            // UniAircraft.Update (including its sensor call) also dereferences Radar.
            // Skip only this captured broken component, never the scheduler or its replacement.
            return fault == null || fault.Released || fault.Restored || fault.Domain != "host-radar"
                || !ReferenceEquals(__instance, fault.Component);
        }

        private static void RcRepairAccepted(object __0, bool __result)
        { if (__result) RcObserveProductionCall(__0, "accepted"); }
        private static void RcInvalidated(object __0, bool __result)
        { if (__result) RcObserveProductionCall(__0, "invalidated"); }
        private static void RcFactoryAttempt(object __0)
        { RcObserveProductionCall(__0, "factory-attempt"); }
        private static void RcRepairCompleted(object __instance, object __0, bool __result)
        {
            if (!__result) return;
            var probe = _active; var fault = probe?._reviewControlFault;
            try
            {
                if (probe == null || !probe.RcCurrent(fault) || fault.Released || fault.Domain != "host-radar"
                    || !ReferenceEquals(Read(probe._runner, "_spawnManager"), __instance)
                    || !ReferenceEquals(fault.AcceptedRepair, __0)) return;
                var world = Read(probe._runner, "_world");
                var record = (Read(Read(world, "World"), "Objects") as IDictionary)?[fault.ObjectId];
                var scope = Read(record, "Scope");
                var native = Read(__0, "Aircraft") as UniAircraft;
                if (record == null || native == null || Convert.ToUInt64(Read(scope, "Session")) != fault.SessionId
                    || Convert.ToUInt32(Read(scope, "Match")) != fault.Match || Convert.ToUInt32(Read(record, "Life")) != fault.Life
                    || fault.Session.GetLocalPlayer()?.LoadoutEpoch != fault.Epoch)
                    throw new InvalidOperationException("Repair completion observation lost its exact scope");
                fault.CompletedRepairs++;
                fault.Completion = new { session = fault.SessionId, match = fault.Match, life = fault.Life, epoch = fault.Epoch,
                    repair = CwReference(__0), completed = Read(__0, "Completed"), frame = Time.frameCount,
                    unscaledTime = Time.unscaledTime, native = native.GetInstanceID(), root = native.gameObject.GetInstanceID(),
                    actor = probe.CwRecord(record),
                    damage = ConsistencyCampaignDamageRecords(world, fault.ObjectId).Select(probe.RcDamageRow).ToArray() };
            }
            catch (Exception error)
            {
                if (fault != null) { fault.MonitorErrors++; if (fault.Events.Count < 64) fault.Events.Add(new { kind = "completion-observer-error", error = error.ToString() }); }
            }
        }

        private static void RcObserveProductionCall(object argument, string kind)
        {
            try { _active?.RcProductionEvent(kind == "factory-attempt" ? Read(argument, "Record") : argument, kind); }
            catch (Exception)
            {
                // Observers must never prevent or throw out of a production call.
                // A lost observation invalidates the control and forbids abort restoration.
                var fault = _active?._reviewControlFault;
                if (fault != null) fault.MonitorErrors++;
            }
        }

        private void RcProductionEvent(object record, string kind)
        {
            var fault = _reviewControlFault;
            if (!RcCurrent(fault) || fault.Released || fault.Domain != "host-radar" || record == null
                || Convert.ToUInt64(Read(record, "Id")) != fault.ObjectId
                || Convert.ToUInt32(Read(record, "Life")) != fault.Life) return;
            bool open = RcCapturedDialogVisible(fault);
            if (open && !RcDialogOpen(fault)) { fault.DialogIdentityLost = true; fault.MonitorErrors++; }
            if (kind == "accepted") { fault.AcceptedRepairs++; fault.AcceptedRepair = Read(Read(_runner, "_localAircraftRepair"), "Repair"); if (open) fault.OpenAcceptedRepairs++; }
            if (kind == "invalidated") { fault.Invalidations++; if (open) fault.OpenInvalidations++; }
            if (kind == "factory-attempt") { fault.FactoryAttempts++; if (open) fault.OpenFactoryAttempts++; }
            if (fault.Events.Count < 64) fault.Events.Add(new { kind, open, frame = Time.frameCount,
                unscaledTime = Time.unscaledTime, version = Read(record, "Version") });
        }

        private void RcInstallObservers()
        {
            if (_reviewControlHooksInstalled) return;
            var world = typeof(Plugin).Assembly.GetType("TCAMultiplayer.Sync.NativeWorldReplication", true);
            var bindings = new[] {
                Tuple.Create(AccessTools.Method(typeof(UniAircraft), "Update"), nameof(RcAllowAircraftUpdate), true),
                Tuple.Create(AccessTools.Method(typeof(PluginRunner), "RequestLocalAircraftRepair"), nameof(RcRepairAccepted), false),
                Tuple.Create(AccessTools.Method(world, "InvalidateLocalNativeViewsForRepair"), nameof(RcInvalidated), false),
                Tuple.Create(AccessTools.Method(typeof(SpawnManager), "CreateLocalAircraftRepair"), nameof(RcFactoryAttempt), true),
                Tuple.Create(AccessTools.Method(typeof(SpawnManager), "CompleteLocalAircraftRepair"), nameof(RcRepairCompleted), false) };
            if (bindings.Any(b => b.Item1 == null)) throw new MissingMethodException("Review control observer API mismatch");
            foreach (var binding in bindings)
            {
                var hook = new HarmonyMethod(typeof(RuntimeProbe), binding.Item2);
                _harmony.Patch(binding.Item1, prefix: binding.Item3 ? hook : null, postfix: binding.Item3 ? null : hook);
            }
            _reviewControlHooksInstalled = true;
        }

        private IEnumerator RcWatch(ReviewControlFault fault)
        {
            // Finite test-only observations, independent of polling/status calls.
            while (RcCurrent(fault) && !fault.Released && !fault.Restored && fault.MonitorFrames < 7200
                && Time.unscaledTime - fault.Started < 90)
            {
                try
                {
                    fault.MonitorFrames++;
                    bool open = RcCapturedDialogVisible(fault);
                    if (open)
                    {
                        fault.OpenFrames++;
                        if (!RcDialogOpen(fault)) { fault.DialogIdentityLost = true; fault.MonitorErrors++; }
                        var aircraft = Aircraft(fault.Session, fault.Session.LocalPeerId);
                        var world = Read(_runner, "_world");
                        var view = ConsistencyView(world, fault.ObjectId);
                        var bodies = Read(world, "_damageBodies") as IDictionary;
                        bool bad = !ReferenceEquals(aircraft, fault.Component) || fault.Root == null
                            || Read(_runner, "_localAircraftRepair") != null
                            || (Read(world, "_restoringActors") as IDictionary)?.Contains(fault.ObjectId) == true
                            || (bool?)Read(bodies?[fault.ObjectId], "RestorePending") == true
                            || !ReferenceEquals(view, fault.InitialView)
                            || !ReferenceEquals(Read(view, "Native"), fault.InitialViewNative);
                        if (bad) fault.OpenBadFrames++;
                        foreach (var a in Resources.FindObjectsOfTypeAll<UniAircraft>())
                            if (a != null && !fault.InitialAircraft.Contains(a.GetInstanceID())) fault.AddedWhileOpen.Add(a.GetInstanceID());
                    }
                    else if (fault.ClosedAt < 0) fault.ClosedAt = Time.unscaledTime;
                }
                catch (Exception ex)
                {
                    fault.MonitorErrors++;
                    if (fault.Events.Count < 64) fault.Events.Add(new { kind = "observer-error", error = ex.ToString() });
                }
                yield return null;
            }
            fault.MonitorFinished = true;
            fault.MonitorStop = fault.Released ? "released" : fault.Restored ? "abort-restored"
                : !RcCurrent(fault) ? "scope-ended" : "bounded-observation-expired";
        }

        private object RcRetained()
        {
            var f = _reviewControlFault;
            if (f == null) return null;
            return new { f.Domain, f.SessionId, f.Match, f.ObjectId, f.Life, f.Epoch, f.Entity,
                f.ComponentId, f.RootId, componentReferenceNull = ReferenceEquals(f.Component, null),
                componentUnityNull = f.Component == null, rootReferenceNull = ReferenceEquals(f.Root, null),
                rootUnityNull = f.Root == null, rootActive = f.Root != null && f.Root.activeInHierarchy,
                f.Started, f.ClosedAt, f.OpenFrames, f.MonitorFrames, f.MonitorErrors, f.MonitorFinished, f.MonitorStop,
                f.AcceptedRepairs, f.Invalidations, f.FactoryAttempts, f.OpenAcceptedRepairs, f.OpenInvalidations,
                f.CompletedRepairs, acceptedRepair = CwReference(f.AcceptedRepair), completion = f.Completion,
                f.OpenFactoryAttempts, f.OpenBadFrames, f.DialogIdentityLost,
                addedAircraftWhileOpen = f.AddedWhileOpen.OrderBy(x => x).ToArray(),
                events = f.Events.ToArray(), f.Restored, f.Released,
                originalRadarIdentity = CwReference(f.Radar),
                originalRadarActive = f.Radar == null ? (bool?)null : f.Radar.IsActive,
                originalRadarRegistrations = f.Radar == null ? 0 : Radar.ActiveRadars.Count(r => ReferenceEquals(r, f.Radar)) };
        }

        private JObject RcDamageRow(object record)
        {
            // Decode accepted bytes only. Never consult or modify the producer's
            // LastState/LastAttacker or invoke a capture/apply/verification method.
            var state = ConsistencyDecode("WorldDamageState", Read(record, "Payload"));
            return ConsistencyObject("record", CwRecord(record), "actor", Read(state, "Actor"),
                "attacker", Read(state, "Attacker"), "attackerPeer", Read(state, "AttackerPeer"),
                "weapon", Read(state, "Weapon"), "destructionReason", Read(state, "AircraftDestructionReason"),
                "parts", ConsistencyRows(Read(state, "Parts"), p => ConsistencyObject("key", Read(p, "Key"),
                    "hp", Read(p, "Hp"), "destroyed", Read(p, "Destroyed"), "detached", Read(p, "Detached"))));
        }

        private JObject RcHostSnapshot(GameSession session)
        {
            var world = Read(_runner, "_world");
            var player = session.GetLocalPlayer();
            var aircraft = Aircraft(session, session.LocalPeerId);
            var record = ConsistencyActorRecord(world, session.LocalPeerId, player.LifeId);
            ulong id = ConsistencyUlong(Read(record, "Id"));
            var bodies = Read(world, "_damageBodies") as IDictionary;
            var body = bodies?[id];
            var flight = FlightGame.Instance;
            var dialog = flight != null ? flight.RearmRefuel : null;
            var operation = RcRearmOperation();
            var scores = Read(_runner, "_scoreTracker") as ScoreTracker;
            return ConsistencyObject("schema", 1, "session", session.SessionId, "match", session.MatchId,
                "peer", session.LocalPeerId, "host", session.IsHost, "life", player.LifeId, "epoch", player.LoadoutEpoch,
                "phase", session.StateMachine.CurrentState.ToString(), "unscaledTime", Time.unscaledTime, "frame", Time.frameCount,
                "record", CwRecord(record), "canonical", ConsistencyCanonicalActor(record),
                "damage", ConsistencyCampaignDamageRecords(world, id).Select(RcDamageRow).ToArray(),
                "native", ConsistencyNative(session, world, session.LocalPeerId, id),
                "root", aircraft != null ? aircraft.gameObject.GetInstanceID() : 0,
                "physics", aircraft == null || aircraft.Rigidbody == null ? null : new {
                    enabled = aircraft.enabled, kinematic = aircraft.Rigidbody.isKinematic,
                    collisions = aircraft.Rigidbody.detectCollisions, constraints = (int)aircraft.Rigidbody.constraints },
                "dialog", new { instance = CwInstance(dialog), open = dialog != null && dialog.gameObject.activeInHierarchy,
                    nativeOpen = flight != null ? Read(flight, "IsRearmMenuOpen") : null,
                    operation = CwReference(operation), aircraft = CwInstance(Read(operation, "Aircraft") as Object),
                    flightAircraft = CwInstance(flight != null ? flight.PlayerAircraft : null),
                    playerAircraft = CwInstance(UniAircraft.Player),
                    spawnerAircraft = CwInstance(Read(Read(_runner, "_spawnManager"), "_localAircraft") as Object),
                    canRearm = flight != null && flight.GetIsRearmAllowed() },
                "repair", new { operation = CwReference(Read(_runner, "_localAircraftRepair")),
                    restoring = (Read(world, "_restoringActors") as IDictionary)?.Contains(id),
                    restorePending = Read(body, "RestorePending"), bodyRoot = CwInstance(Read(body, "Root") as Object) },
                "scores", new { players = session.Players.Values.OrderBy(p => p.PeerId).Select(p => new {
                    peer = p.PeerId, kills = p.Kills, deaths = p.Deaths, assists = p.Assists }).ToArray(),
                    teams = scores == null ? null : Enumerable.Range(1, 4).Select(t => scores.GetTeamKills((MultiplayerTeam)t)).ToArray() },
                "retained", RcRetained(), "suppressedTypes", Suppressed.OrderBy(x => x).Select(x => (int)x).ToArray());
        }

        private JObject RcSnapshot(GameSession session, string domain, JObject command)
        {
            if (domain == "host-radar") return RcHostSnapshot(session);
            if (domain == "aircraft-readback")
            {
                if ((string)command["op"] != "status") throw new ArgumentException("Aircraft readback is passive status only");
                ulong peer = (ulong?)command["peer"] ?? throw new ArgumentException("Explicit readback peer required");
                var snapshot = ConsistencyAircraftState(session, peer);
                var readbackWorld = Read(_runner, "_world");
                snapshot["damageRecords"] = new JArray(ConsistencyCampaignDamageRecords(readbackWorld, (ulong)snapshot["actorId"]).Select(RcDamageRow));
                snapshot["suppressedTypes"] = new JArray(Suppressed.OrderBy(x => x).Select(x => (int)x));
                return snapshot;
            }
            if (domain != "campaign-component" || !session.IsCampaignPvE) throw new ArgumentException("Unknown/inapplicable review domain");
            var world = Read(_runner, "_world");
            var manager = Read(_runner, "_campaignPvE") as CampaignPvEManager;
            if (world == null || manager == null) throw new InvalidOperationException("Campaign unavailable");
            // Existing snapshot only reads game/production state and retains test-owned observations.
            return ConsistencyObject("schema", 1, "session", session.SessionId, "match", session.MatchId,
                "unscaledTime", Time.unscaledTime, "frame", Time.frameCount,
                "campaign", ConsistencyCampaignSnapshot(session, world, manager, command), "retained", RcRetained());
        }

        private static void RcExpect(JObject expected, string key, object actual)
        {
            if (expected == null || expected[key] == null || !JToken.DeepEquals(expected[key], JToken.FromObject(actual)))
                throw new InvalidOperationException("REVIEW_GUARD_MISMATCH " + key + ": expected " + expected?[key] + ", actual " + actual);
        }

        private object ConsistencyReviewControls(GameSession session, JObject command)
        {
            if (!Environment.GetCommandLineArgs().Contains("--tcamp-probe-consistency-world")
                || !_silent || !_holdAircraft || !Application.isBatchMode || session == null)
                throw new InvalidOperationException("Requires explicit --tcamp-probe-consistency-world and silent held batch session");
            string domain = (string)command["domain"] ?? "host-radar", op = (string)command["op"] ?? "status";
            if (domain == "aircraft-readback" && op != "status") throw new ArgumentException("Aircraft readback is passive status only");
            if (op == "status") return RcSnapshot(session, domain, command);
            if (op == "cleanup") return RcCleanup(session, command);
            if (op != "inject") throw new ArgumentException("Only status, inject and cleanup are allowed");
            RcAssertNativeAssembly();
            if (_reviewControlFault != null && !_reviewControlFault.Released) throw new InvalidOperationException("Prior control still owned");
            if (Suppressed.Count != 0 || session.StateMachine.CurrentState.ToString() != "InGame")
                throw new InvalidOperationException("Requires unsuppressed real flight");
            var expected = command["expected"] as JObject;
            RcExpect(expected, "session", session.SessionId); RcExpect(expected, "match", session.MatchId);
            var before = RcSnapshot(session, domain, command);
            object record; Component native; uint entity = 0;
            if (domain == "host-radar")
            {
                if (!session.IsHost || session.IsCampaignPvE) throw new InvalidOperationException("Host-own dogfight Radar control only");
                var player = session.GetLocalPlayer();
                native = Aircraft(session, session.LocalPeerId);
                record = ConsistencyActorRecord(Read(_runner, "_world"), session.LocalPeerId, player.LifeId);
                RcExpect(expected, "peer", session.LocalPeerId); RcExpect(expected, "epoch", player.LoadoutEpoch);
                RcExpect(expected, "dialog", (int?)before["dialog"]["instance"] ?? 0);
                RcExpect(expected, "rearmOperation", (int)before["dialog"]["operation"]);
                if (native == null || !player.IsAlive || player.IsAwaitingRespawn || (bool?)before["canonical"]?["alive"] != true
                    || (bool?)before["dialog"]["open"] != true || (bool?)before["dialog"]["nativeOpen"] != true
                    || (int)before["dialog"]["operation"] == 0 || before["damage"].Count() != 1
                    || (int)before["repair"]["operation"] != 0 || (bool?)before["repair"]["restoring"] == true
                    || (bool?)before["repair"]["restorePending"] == true)
                    throw new InvalidOperationException("Exact living real rearm operation/damage baseline not established");
                foreach (string key in new[] { "aircraft", "flightAircraft", "playerAircraft", "spawnerAircraft" })
                    if ((int?)before["dialog"][key] != native.GetInstanceID()) throw new InvalidOperationException("Dialog/root ownership mismatch: " + key);
                if (!ReferenceEquals(_consistencyBrokenPhysicsRoot, null)) throw new InvalidOperationException("Another physics fault owns the safety guard");
                var radar = ((UniAircraft)native).Radar;
                if (radar == null || !ReferenceEquals(radar.OwnTarget, ((UniAircraft)native).Target)) throw new InvalidOperationException("Original owned Radar missing");
                RcExpect(expected, "radar", CwReference(radar));
            }
            else if (domain == "campaign-component")
            {
                if (session.IsHost || !session.IsCampaignPvE) throw new InvalidOperationException("Client campaign component only");
                entity = (uint?)command["entity"] ?? throw new ArgumentException("entity required");
                var world = Read(_runner, "_world");
                record = ConsistencyCampaignActorRecord(world, entity);
                var entities = Read(_runner, "_campaignEntities") as CampaignEntityStateManager;
                native = ConsistencyCampaignNative(entities, ConsistencyCampaignClientState(entities, entity), entity);
                var packet = PacketSerializer.DeserializeCampaignEntityState((byte[])Read(record, "Payload"));
                if (!packet.IsAlive || packet.Destroyed || native == null || !(native is JVehicle2 || native is UniAircraft)
                    || native is UniAircraft a && session.Players.Keys.Any(p => ReferenceEquals(Aircraft(session, p), a)))
                    throw new InvalidOperationException("Exact living non-player campaign component required");
                if ((Read(record, "Kind").ToString() == "Vehicle") != (native is JVehicle2)
                    || !string.Equals(packet.DataName, Read(Read(native, "Data"), "Name") as string, StringComparison.Ordinal))
                    throw new InvalidOperationException("Campaign component type/data does not belong to the accepted actor");
                RcExpect(expected, "entity", entity); RcExpect(expected, "kind", Read(record, "Kind").ToString());
                var view = ConsistencyView(world, (ulong)Read(record, "Id"));
                var application = Read(view, "Application");
                if ((bool?)Read(application, "Pending") != false || (bool?)Read(application, "Deferred") != false
                    || !Equals(Read(application, "VerifiedVersion"), Read(record, "Version"))
                    || !Equals(Read(view, "AppliedVersion"), Read(record, "Version")))
                    throw new InvalidOperationException("REVIEW_SETUP_NOT_VERIFIED: wait for current campaign version before component loss");
            }
            else throw new ArgumentException("Unknown review domain");
            if (record == null || native == null) throw new InvalidOperationException("Canonical/native object absent");
            RcExpect(expected, "object", Read(record, "Id")); RcExpect(expected, "life", Read(record, "Life"));
            RcExpect(expected, "native", native.GetInstanceID()); RcExpect(expected, "root", native.gameObject.GetInstanceID());
            // Caller may request an exact external version. Atomic pinning is explicit:
            // the before snapshot and recheck below occur in this SAME main-thread command,
            // avoiding a 50 Hz pose-version race between separate disk commands.
            if ((bool?)command["pinCurrentVersion"] != true) RcExpect(expected, "version", Read(record, "Version"));
            uint version = Convert.ToUInt32(Read(record, "Version"));
            var scope = Read(record, "Scope");
            RcExpect(expected, "session", Read(scope, "Session")); RcExpect(expected, "match", Read(scope, "Match"));
            var fault = new ReviewControlFault { Session = session, SessionId = session.SessionId, Match = session.MatchId,
                Domain = domain, ObjectId = (ulong)Read(record, "Id"), Life = (uint)Read(record, "Life"),
                Epoch = domain == "host-radar" ? session.GetLocalPlayer().LoadoutEpoch : 0,
                Entity = entity, Component = native, Root = native.gameObject,
                ComponentId = native.GetInstanceID(), RootId = native.gameObject.GetInstanceID(), Started = Time.unscaledTime };
            if (domain == "host-radar")
            {
                RcInstallObservers();
                fault.Radar = ((UniAircraft)native).Radar;
                fault.Dialog = FlightGame.Instance.RearmRefuel; fault.RearmOperation = RcRearmOperation();
                fault.InitialView = ConsistencyView(Read(_runner, "_world"), fault.ObjectId);
                fault.InitialViewNative = Read(fault.InitialView, "Native");
                foreach (var a in Resources.FindObjectsOfTypeAll<UniAircraft>()) if (a != null) fault.InitialAircraft.Add(a.GetInstanceID());
            }
            // Pin exact record reference/version and original native identity before mutation.
            var current = (Read(Read(Read(_runner, "_world"), "World"), "Objects") as IDictionary)?[fault.ObjectId];
            if (!ReferenceEquals(current, record) || Convert.ToUInt32(Read(current, "Version")) != version)
                throw new InvalidOperationException("Pinned current record changed before injection");
            _reviewControlFault = fault;
            if (domain == "host-radar")
            {
                _consistencyBrokenPhysicsRoot = (UniAircraft)native;
                ConsistencySet(native, "Radar", null); // ONLY host-native fault: no budgets, damage or records edited.
                StartCoroutine(RcWatch(fault));
            }
            else
            {
                ConsistencyCampaignRememberBody(entity, native);
                Object.DestroyImmediate(native); // Retain the independent GameObject. No root deletion or factory.
            }
            return new { before, after = RcSnapshot(session, domain, command), expected = expected.DeepClone(),
                pinnedVersion = version, pinnedRecord = CwRecord(current),
                versionGuard = (bool?)command["pinCurrentVersion"] == true ? "atomic-current-before-and-after" : "caller-exact",
                boundary = "Native reference/component loss only; no adapter, readiness, factory, world/budget edits. Host fault skips captured UniAircraft Update/FixedUpdate only." };
        }

        private object RcCleanup(GameSession session, JObject command)
        {
            var f = _reviewControlFault;
            if (f == null) return new { outcome = "nothing-owned" };
            var expected = command["expected"] as JObject;
            RcExpect(expected, "session", f.SessionId); RcExpect(expected, "match", f.Match);
            RcExpect(expected, "object", f.ObjectId); RcExpect(expected, "life", f.Life);
            RcExpect(expected, "native", f.ComponentId); RcExpect(expected, "root", f.RootId);
            string outcome = "observation-released";
            if (f.Domain == "host-radar" && f.Component != null)
            {
                var aircraft = f.Component as UniAircraft;
                var world = Read(_runner, "_world");
                var body = (Read(world, "_damageBodies") as IDictionary)?[f.ObjectId];
                bool untouched = RcCurrent(f) && session.GetLocalPlayer().LifeId == f.Life
                    && session.GetLocalPlayer().LoadoutEpoch == f.Epoch && ReferenceEquals(Aircraft(session, session.LocalPeerId), aircraft)
                    && ReferenceEquals(FlightGame.Instance?.PlayerAircraft, aircraft) && ReferenceEquals(UniAircraft.Player, aircraft)
                    && f.AcceptedRepairs == 0 && f.Invalidations == 0 && f.FactoryAttempts == 0
                    && f.MonitorErrors == 0 && !f.DialogIdentityLost
                    && Read(_runner, "_localAircraftRepair") == null
                    && (Read(world, "_restoringActors") as IDictionary)?.Contains(f.ObjectId) != true
                    && (bool?)Read(body, "RestorePending") != true;
                if (aircraft.Radar == null && untouched)
                { ConsistencySet(aircraft, "Radar", f.Radar); f.Restored = true; outcome = "original-radar-reference-restored-to-untouched-original-root"; }
                else if (aircraft.Radar == null)
                    return new { outcome = "refused-owned-repair-or-scope-change", retained = RcRetained(),
                        boundary = "No new root overwritten; leave safety gate until parent restores owned processes" };
            }
            f.Released = true;
            if (ReferenceEquals(_consistencyBrokenPhysicsRoot, f.Component)) _consistencyBrokenPhysicsRoot = null;
            return new { outcome, retained = RcRetained(),
                boundary = "No campaign resurrection, no factory reinsertion, no original helper placed on a new root" };
        }
    }
}
