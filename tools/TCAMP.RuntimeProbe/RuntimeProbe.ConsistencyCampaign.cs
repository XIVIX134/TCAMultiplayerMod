using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Falcon.Damage;
using Falcon.Game2;
using Falcon.Game2.Arena2;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using UnityEngine;
using Object = UnityEngine.Object;
using GameState = TCAMultiplayer.Core.GameState;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        // Test observations only. Neither accepted records nor application receipts are written here.
        private CampaignPvEManager _consistencyCampaignObservedManager;
        private GameSession _consistencyCampaignObservedSession;
        private uint _consistencyCampaignObservedMatch;
        private int _consistencyCampaignCompletions, _consistencyCampaignObjectives, _consistencyCampaignFailures;
        private int _consistencyCampaignSuccessEvents, _consistencyCampaignFailEvents;
        // One temporarily withheld native registry entry, scoped to its exact session/match.
        private StrategicTarget2 _consistencyCampaignWithheldTarget;
        private string _consistencyCampaignWithheldName;
        private GameSession _consistencyCampaignWithheldSession;
        private uint _consistencyCampaignWithheldMatch;
        private sealed class CampaignBodyObservation
        {
            internal uint Entity;
            internal Component Component;
            internal GameObject Root;
            internal int ComponentId, RootId;
        }
        private readonly List<CampaignBodyObservation> _consistencyCampaignBodies = new List<CampaignBodyObservation>();
        private readonly List<object> _consistencyCampaignTransitions = new List<object>();
        private int _consistencyCampaignTransitionOverflow, _consistencyCampaignTransitionErrors;

        private object ConsistencyCampaign(GameSession session, JObject command)
        {
            if (!Environment.GetCommandLineArgs().Contains("--tcamp-probe-consistency-world"))
                throw new InvalidOperationException("Requires --tcamp-probe-consistency-world");
            if (session == null || !session.IsCampaignPvE)
                throw new InvalidOperationException("Requires an active campaign session");
            var replication = Read(_runner, "_world") ?? throw new InvalidOperationException("World replication absent");
            var manager = Read(_runner, "_campaignPvE") as CampaignPvEManager
                ?? throw new InvalidOperationException("Campaign manager absent");
            string op = (string)command["op"] ?? "observe";
            if (op == "detach-observers")
            {
                if (_consistencyCampaignWithheldName != null)
                    throw new InvalidOperationException("Restore the withheld target first");
                ConsistencyCampaignDetachObservers();
                return new { detached = true };
            }
            ConsistencyCampaignObserveEvents(session, manager);
            if (op == "observe" || op == "status") return ConsistencyCampaignSnapshot(session, replication, manager, command);
            if (op != "corrupt" && op != "restore-target") throw new ArgumentException("Unknown campaign op: " + op);
            if (session.IsHost) throw new InvalidOperationException("Campaign consistency mutations are client-only");
            var before = ConsistencyCampaignSnapshot(session, replication, manager, command);
            object mutation = op == "restore-target"
                ? ConsistencyCampaignRestoreTarget(session)
                : ConsistencyCampaignCorrupt(session, replication, manager, command);
            return new { before, mutation, after = ConsistencyCampaignSnapshot(session, replication, manager, command) };
        }

        private object ConsistencyCampaignCorrupt(GameSession session, object replication, CampaignPvEManager manager, JObject command)
        {
            string fault = (string)command["fault"] ?? throw new ArgumentException("fault is required");
            var runtime = Read(manager, "_runtime") ?? throw new InvalidOperationException("Native runtime absent");
            if (fault == "runtime-values")
            {
                foreach (string name in new[] { "TicketsBlue", "TicketsRed", "PilotsAvailable" })
                    ConsistencyCampaignWrite(runtime, name, checked(Convert.ToInt32(Read(runtime, name)) + 1));
                return new { fault };
            }
            if (fault == "objective")
            {
                string name = (string)command["objective"] ?? throw new ArgumentException("objective is required");
                object record = ConsistencyCampaignRecords(replication).Single(r => Read(r, "Kind").ToString() == "CampaignState");
                var packet = PacketSerializer.DeserializeCampaignRuntimeSnapshot((byte[])Read(record, "Payload"));
                if (!(packet.Objectives ?? Array.Empty<CampaignObjectiveState>()).Any(o => o.ObjectiveName == name))
                    throw new ArgumentException("Objective must exist in the accepted canonical snapshot");
                var completed = Read(runtime, "CompletedObjectives") as HashSet<string>;
                var failed = Read(runtime, "FailedObjectives") as HashSet<string>;
                if (completed == null || failed == null) throw new InvalidOperationException("Native objective sets absent");
                // Toggle real runtime data; do not invoke objective notification methods.
                if (!completed.Remove(name)) completed.Add(name);
                failed.Remove(name);
                return new { fault, objective = name };
            }
            if (fault == "completion")
            {
                bool complete = !Convert.ToBoolean(Read(runtime, "IsMissionComplete"));
                if (ArenaGame.Instance == null) throw new InvalidOperationException("ArenaGame absent");
                ConsistencyCampaignWrite(runtime, "IsMissionComplete", complete);
                ConsistencyCampaignWrite(ArenaGame.Instance, "IsArenaMissionComplete", complete);
                var reason = (ArenaMissionCompleteReason)Read(runtime, "CompletedReason");
                var other = Enum.GetValues(typeof(ArenaMissionCompleteReason)).Cast<ArenaMissionCompleteReason>().First(x => x != reason);
                ConsistencyCampaignWrite(runtime, "CompletedReason", other);
                return new { fault, complete, reason = Convert.ToInt32(other) };
            }
            if (fault == "target-presence" || fault == "target-state")
            {
                string name = (string)command["target"] ?? throw new ArgumentException("target is required");
                object record = ConsistencyCampaignRecords(replication).Single(r => Read(r, "Kind").ToString() == "CampaignState");
                var packet = PacketSerializer.DeserializeCampaignRuntimeSnapshot((byte[])Read(record, "Payload"));
                if (!(packet.StrategicTargets ?? Array.Empty<CampaignStrategicTargetState>()).Any(t => t.TargetName == name))
                    throw new ArgumentException("Target must exist in the accepted canonical snapshot");
                if (!StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(name, out var target) || target == null)
                    throw new InvalidOperationException("Required native target is already absent");
                if (fault == "target-state")
                {
                    target.Strength += 1; target.Supply = checked(target.Supply + 1);
                    target.IsTargetArenaActive = false;
                    return new { fault, target = name, instance = target.GetInstanceID() };
                }
                if (_consistencyCampaignWithheldName != null) throw new InvalidOperationException("Restore the earlier withheld target first");
                _consistencyCampaignWithheldTarget = target; _consistencyCampaignWithheldName = name;
                _consistencyCampaignWithheldSession = session; _consistencyCampaignWithheldMatch = session.MatchId;
                StrategicTarget2.AllLoadedTargetsByMapName.Remove(name);
                return new { fault, target = name, instance = target.GetInstanceID(), boundary = "Native registry entry withheld; live target object retained" };
            }

            uint entity = (uint?)command["entity"] ?? throw new ArgumentException("entity is required for actor faults");
            object actorRecord = ConsistencyCampaignActorRecord(replication, entity);
            var actorPacket = PacketSerializer.DeserializeCampaignEntityState((byte[])Read(actorRecord, "Payload"));
            var entities = Read(_runner, "_campaignEntities") as CampaignEntityStateManager;
            var state = ConsistencyCampaignClientState(entities, entity);
            var native = ConsistencyCampaignNative(entities, state, entity);
            if (!actorPacket.IsAlive || state == null || native == null || ConsistencyCampaignTarget(native) == null)
                throw new InvalidOperationException("Requires a living, bound client campaign actor");
            if (fault == "faction" || fault == "target")
            {
                uint otherEntity = (uint?)command["otherEntity"] ?? throw new ArgumentException("otherEntity is required");
                if (otherEntity == entity) throw new ArgumentException("Choose another living actor of the opposing coalition");
                object otherRecord = ConsistencyCampaignActorRecord(replication, otherEntity);
                var otherPacket = PacketSerializer.DeserializeCampaignEntityState((byte[])Read(otherRecord, "Payload"));
                var otherNative = ConsistencyCampaignNative(entities, ConsistencyCampaignClientState(entities, otherEntity), otherEntity);
                var otherTarget = ConsistencyCampaignTarget(otherNative);
                if (!otherPacket.IsAlive || otherTarget == null || otherTarget.IsDestroyed
                    || otherPacket.Coalition == actorPacket.Coalition || (byte)otherTarget.Coalition != otherPacket.Coalition
                    || otherTarget.Faction != otherPacket.FactionName)
                    throw new InvalidOperationException("Opposing native candidate is not ready or no longer matches its canonical identity");
                if (fault == "target") ConsistencyCampaignWrite(native, "Target", otherTarget);
                else
                {
                    var target = ConsistencyCampaignTarget(native);
                    ConsistencyCampaignWrite(target, "Faction", otherTarget.Faction);
                    ConsistencyCampaignWrite(target, "Coalition", otherTarget.Coalition);
                }
                return new { fault, entity, otherEntity, otherTarget = otherTarget.GetInstanceID() };
            }
            if (fault == "controller")
            {
                var controller = Read(state, "Controller") as Behaviour;
                if (controller == null) throw new InvalidOperationException("Actor controller absent");
                // Corrupt the native controller, never the accepted state's buffer or sequence.
                ConsistencyCampaignWrite(controller, "_buffer", null);
                controller.enabled = false;
                return new { fault, entity, controller = controller.GetInstanceID() };
            }
            if (fault == "required-part")
            {
                ulong actor = Convert.ToUInt64(Read(actorRecord, "Id"));
                string key = (string)command["part"] ?? throw new ArgumentException("part is required (canonical damage key)");
                var body = (Read(replication, "_damageBodies") as IDictionary)?[actor];
                var part = (Read(body, "ByKey") as IDictionary)?[key];
                var damage = Read(part, "Damage") as Damageable;
                var damageRecord = ConsistencyCampaignDamageRecords(replication, actor).Single();
                var canonical = ConsistencyCampaignDecodeDamage(replication, damageRecord);
                var expected = (Read(canonical, "Parts") as IEnumerable)?.Cast<object>().SingleOrDefault(p => (string)Read(p, "Key") == key);
                if (damage == null || expected == null || Convert.ToBoolean(Read(expected, "Destroyed"))
                    || Convert.ToBoolean(Read(expected, "Detached")) || Convert.ToInt32(Read(expected, "Hp")) <= 0
                    || !damage.transform.IsChildOf(native.transform))
                    throw new InvalidOperationException("Part must be a present, living, canonically required damage component");
                int instance = damage.GetInstanceID();
                // Synchronous component loss lets the response prove actual absence before the next audit.
                Object.DestroyImmediate(damage);
                return new { fault, entity, part = key, removedInstance = instance, boundary = "Deleted Damageable component only; no canonical damage write or kill invocation" };
            }
            if (fault == "body")
            {
                int instance = native.GetInstanceID();
                Object.DestroyImmediate(native.gameObject);
                return new { fault, entity, removedInstance = instance };
            }
            throw new ArgumentException("Unknown campaign fault: " + fault);
        }

        private object ConsistencyCampaignRestoreTarget(GameSession session)
        {
            if (_consistencyCampaignWithheldName == null) throw new InvalidOperationException("No target is withheld");
            if (!ReferenceEquals(session, _consistencyCampaignWithheldSession) || session.MatchId != _consistencyCampaignWithheldMatch)
                throw new InvalidOperationException("Withheld target belongs to a different session/match; never insert it here");
            var target = _consistencyCampaignWithheldTarget;
            string name = _consistencyCampaignWithheldName;
            if (target == null || target.name != name) throw new InvalidOperationException("Original native target no longer exists with its original name");
            if (StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(name, out var current) && !ReferenceEquals(current, target))
                throw new InvalidOperationException("A different native target owns this name; refusing to overwrite it");
            StrategicTarget2.AllLoadedTargetsByMapName[name] = target;
            _consistencyCampaignWithheldTarget = null; _consistencyCampaignWithheldName = null;
            _consistencyCampaignWithheldSession = null;
            return new { restored = name, instance = target.GetInstanceID() };
        }

        private object ConsistencyCampaignSnapshot(GameSession session, object replication, CampaignPvEManager manager, JObject command)
        {
            var records = ConsistencyCampaignRecords(replication).ToArray();
            var views = Read(replication, "_views") as IDictionary;
            var entities = Read(_runner, "_campaignEntities") as CampaignEntityStateManager;
            uint? requested = (uint?)command["entity"];
            var actors = new List<object>();
            foreach (object record in records.Where(r => ConsistencyCampaignIsActor(r)))
            {
                var packet = PacketSerializer.DeserializeCampaignEntityState((byte[])Read(record, "Payload"));
                if (requested.HasValue && packet.EntityId != requested.Value && (uint?)command["otherEntity"] != packet.EntityId) continue;
                ulong id = Convert.ToUInt64(Read(record, "Id"));
                object state = ConsistencyCampaignClientState(entities, packet.EntityId);
                var native = ConsistencyCampaignNative(entities, state, packet.EntityId);
                var worldTarget = (Read(replication, "_targets") as IDictionary)?[id] as Target;
                // Host campaign aircraft are discovered through native target registration,
                // not through the client aircraft spawner. Do not conceal a broken client pointer.
                if (session.IsHost && native == null && worldTarget != null)
                {
                    native = worldTarget.GetComponentInParent<UniAircraft>();
                    if (native == null) native = worldTarget.GetComponentInParent<JVehicle2>();
                }
                var target = ConsistencyCampaignTarget(native);
                ConsistencyCampaignRememberBody(packet.EntityId, native);
                var controller = Read(state, "Controller") as Behaviour;
                var buffer = Read(state, "Buffer");
                var controllerBuffer = controller != null ? Read(controller, "_buffer") : null;
                var controllerNative = controller != null ? Read(controller, native is JVehicle2 ? "_vehicle" : "_aircraft") as Component : null;
                var damageBody = (Read(replication, "_damageBodies") as IDictionary)?[id];
                var bodyRoot = Read(damageBody, "Root") as Component;
                var boundTarget = Read(state, "BoundTarget") as Target;
                var boundVehicle = Read(state, "BoundVehicle") as Component;
                var reverse = Read(entities, native is JVehicle2 ? "_boundClientVehicles" : "_clientAircraftByInstance") as IDictionary;
                var damage = ConsistencyCampaignDamageRecords(replication, id).Select(d => new {
                    record = ConsistencyCampaignRecord(d, views),
                    actor = Read(ConsistencyCampaignDecodeDamage(replication, d), "Actor"),
                    parts = ConsistencyCampaignExpectedParts(replication, d)
                }).ToArray();
                var primary = Read(damageBody, "Primary") as Damageable;
                var primaryPart = (Read(damageBody, "Parts") as IEnumerable)?.Cast<object>()
                    .FirstOrDefault(p => !ReferenceEquals(primary, null) && ReferenceEquals(Read(p, "Damage"), primary));
                var trackedParts = (Read(damageBody, "Parts") as IEnumerable)?.Cast<object>().Select(p => {
                    var d = Read(p, "Damage") as Damageable;
                    var wing = Read(p, "Wing") as WingDamage;
                    return new { key = Read(p, "Key"), instance = ConsistencyCampaignInstance(d), present = d != null,
                        hp = d != null ? (int?)d.HitPoints : null, destroyed = d != null ? (bool?)d.IsDestroyed : null,
                        wasWing = Read(p, "WasWing"), wingInstance = ConsistencyCampaignInstance(wing),
                        attached = wing != null && bodyRoot != null && wing.transform.IsChildOf(bodyRoot.transform),
                        inActorHierarchy = d != null && native != null && d.transform.IsChildOf(native.transform) };
                }).ToArray();
                var tombstones = Read(entities, "_endedEntityTombstones") as IEnumerable;
                actors.Add(new {
                    entity = packet.EntityId, record = ConsistencyCampaignRecord(record, views),
                    terminal = ConsistencyCampaignTerminal(entities, state, packet.EntityId),
                    observedRoots = _consistencyCampaignBodies.Where(b => b.Entity == packet.EntityId).Select(b => new {
                        componentId = b.ComponentId, rootId = b.RootId,
                        componentUnityNull = b.Component == null, rootReferenceNull = ReferenceEquals(b.Root, null),
                        rootUnityNull = b.Root == null, rootActive = b.Root != null && b.Root.activeInHierarchy }).ToArray(),
                    canonical = new { sequence = packet.SequenceNumber, type = packet.EntityType, data = packet.DataName,
                        faction = packet.FactionName, coalition = packet.Coalition, alive = packet.IsAlive, destroyed = packet.Destroyed,
                        turrets = packet.Turrets },
                    state = new { identity = ConsistencyCampaignIdentity(state), sequence = Read(state, "LastSequenceNumber"),
                        lastPacketSequence = Read(Read(state, "LastPacket"), "SequenceNumber"),
                        hasSequence = Read(state, "HasReceivedSequence"), stale = false, // replicas no longer expire on packet silence ended = Read(state, "IsEnded"),
                        bufferIdentity = ConsistencyCampaignIdentity(buffer), boundTargetAvailable = ConsistencyCampaignMember(state, "BoundTarget") != null,
                        boundTarget = ConsistencyCampaignInstance(boundTarget), boundVehicleAvailable = ConsistencyCampaignMember(state, "BoundVehicle") != null,
                        boundVehicle = ConsistencyCampaignInstance(boundVehicle),
                        reverseOwner = native != null && reverse != null && reverse.Contains(native) ? reverse[native] : null,
                        tombstoned = tombstones == null ? (bool?)null : tombstones.Cast<object>().Any(x => Convert.ToUInt32(x) == packet.EntityId) },
                    native = new { instance = ConsistencyCampaignInstance(native), root = native != null ? native.gameObject.GetInstanceID() : 0,
                        type = native?.GetType().FullName, data = native != null ? Read(Read(native, "Data"), "Name") : null,
                        active = native != null && native.gameObject.activeInHierarchy,
                        enabled = native is Behaviour behaviour ? (bool?)behaviour.enabled : null,
                        target = ConsistencyCampaignTargetSnapshot(target),
                        worldTarget = ConsistencyCampaignTargetSnapshot(worldTarget),
                        hierarchyTargets = native != null ? native.GetComponentsInChildren<Target>(true).Select(t => ConsistencyCampaignTargetSnapshot(t)).ToArray() : null,
                        hp = native != null ? Read(Read(native, "Damage"), "HitPoints") : null,
                        primaryDestroyed = native != null ? Read(Read(native, "Damage"), "IsDestroyed") : null,
                        invincible = native != null ? Read(Read(native, "Damage"), "IsInvincible") : null,
                        damageMultiplier = native != null ? Read(Read(native, "Damage"), "DifficultyMultiplier") : null,
                        damage = native != null ? native.GetComponentsInChildren<Damageable>(true).Select(d => new {
                            key = ConsistencyCampaignPartKey(native.transform, d), instance = d.GetInstanceID(), hp = d.HitPoints,
                            maxHp = d.MaxHitpoints, destroyed = d.IsDestroyed }).OrderBy(p => p.key, StringComparer.Ordinal).ToArray() : null,
                        stores = ConsistencyCampaignStores(native) },
                    controller = new { instance = ConsistencyCampaignInstance(controller), enabled = controller != null && controller.enabled,
                        gameObject = controller != null ? controller.gameObject.GetInstanceID() : 0,
                        native = ConsistencyCampaignInstance(controllerNative), bufferIdentity = ConsistencyCampaignIdentity(controllerBuffer),
                        sameBuffer = buffer != null && ReferenceEquals(buffer, controllerBuffer) },
                    damageBinding = new { identity = ConsistencyCampaignIdentity(damageBody), root = ConsistencyCampaignInstance(bodyRoot),
                        primaryKey = Read(primaryPart, "Key"),
                        primaryManagedHp = !ReferenceEquals(primary, null) ? (int?)primary.HitPoints : null,
                        primaryManagedDestroyed = !ReferenceEquals(primary, null) ? (bool?)primary.IsDestroyed : null,
                        targetAvailable = ConsistencyCampaignMember(damageBody, "Target") != null,
                        target = ConsistencyCampaignInstance(Read(damageBody, "Target") as Object), parts = trackedParts },
                    damage
                });
            }
            object runtime = Read(manager, "_runtime"), mission = Read(manager, "_missionParams");
            object runtimeRecord = records.SingleOrDefault(r => Read(r, "Kind").ToString() == "CampaignState");
            CampaignRuntimeSnapshotPacket? accepted = runtimeRecord == null ? (CampaignRuntimeSnapshotPacket?)null
                : PacketSerializer.DeserializeCampaignRuntimeSnapshot((byte[])Read(runtimeRecord, "Payload"));
            var requiredTargets = accepted?.StrategicTargets ?? Array.Empty<CampaignStrategicTargetState>();
            var game = ArenaGame.Instance;
            var scores = Read(_runner, "_scoreTracker") as ScoreTracker ?? Read(replication, "_scores") as ScoreTracker;
            return new {
                session = session.SessionId, match = session.MatchId, host = session.IsHost, localPeer = session.LocalPeerId, frame = Time.frameCount,
                realtime = Time.realtimeSinceStartup, unscaledTime = Time.unscaledTime, simulationTime = Time.fixedTime,
                terminalSchema = 1, readiness = ConsistencyCampaignReadiness(session, replication, records, views),
                transitions = (bool?)command["transitionSample"] == true ? null : _consistencyCampaignTransitions.ToArray(),
                transitionOverflow = _consistencyCampaignTransitionOverflow, transitionErrors = _consistencyCampaignTransitionErrors,
                suppressedTypes = Suppressed.OrderBy(x => x).Select(x => (int)x).ToArray(), suppressed = _suppressedCount,
                runtime = new {
                    record = runtimeRecord == null ? null : ConsistencyCampaignRecord(runtimeRecord, views), canonical = accepted,
                    identity = ConsistencyCampaignIdentity(runtime), gameRuntimeIdentity = ConsistencyCampaignIdentity(game != null ? Read(game, "Runtime") : null),
                    missionIdentity = ConsistencyCampaignIdentity(mission), runtimeMissionIdentity = ConsistencyCampaignIdentity(Read(runtime, "MissionData")),
                    ticketsBlue = Read(runtime, "TicketsBlue"), ticketsRed = Read(runtime, "TicketsRed"), pilots = Read(runtime, "PilotsAvailable"),
                    playerCoalition = runtime != null ? (byte?)Convert.ToByte(Read(runtime, "PlayerCoalition")) : null,
                    completed = Read(runtime, "IsMissionComplete"), gameCompleted = game != null ? Read(game, "IsArenaMissionComplete") : null,
                    reason = runtime != null ? (int?)Convert.ToInt32(Read(runtime, "CompletedReason")) : null,
                    objectiveDefinitions = (Read(Read(mission, "Arena"), "Objectives") as IEnumerable)?.Cast<object>().Select(o => Read(o, "Name")?.ToString()).OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                    completedObjectives = (Read(runtime, "CompletedObjectives") as IEnumerable)?.Cast<string>().OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                    failedObjectives = (Read(runtime, "FailedObjectives") as IEnumerable)?.Cast<string>().OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                    sequence = Read(manager, "_lastAppliedSnapshotSequence"), accepted = Read(manager, "_hasAppliedSnapshot"),
                    lastTimeSync = Read(manager, "_lastTimeSyncTime"), hostClock = Read(manager, "_hostCurrentTimeSeconds"),
                    timePasses = Read(manager, "_missionTimePasses"), strategicRunning = StrategicTarget2.IsArenaRunning,
                    targets = requiredTargets.Select(t => {
                        StrategicTarget2.AllLoadedTargetsByMapName.TryGetValue(t.TargetName, out var native);
                        return new { name = t.TargetName, present = native != null, instance = ConsistencyCampaignInstance(native),
                            nativeName = native != null ? native.name : null, active = native != null && native.IsTargetArenaActive,
                            faction = native != null ? native.Faction?.Name : null,
                            coalition = native != null && native.Faction != null ? (byte?)native.Coalition : null,
                            strength = native != null ? (float?)native.Strength : null, strengthMax = native != null ? (float?)native.StrengthMax : null,
                            supply = native != null ? (int?)native.Supply : null, disabled = native != null ? (bool?)native.IsTargetDestroyed : null,
                            capturing = native != null ? (bool?)native.IsBeingCaptured : null };
                    }).ToArray(),
                    withheldTarget = _consistencyCampaignWithheldName
                },
                actors,
                scores = new {
                    available = scores != null,
                    players = session.Players.Values.OrderBy(p => p.PeerId).Select(p => new { peer = p.PeerId, life = p.LifeId,
                        alive = p.IsAlive, kills = p.Kills, deaths = p.Deaths, assists = p.Assists }).ToArray(),
                    teams = scores != null ? Enumerable.Range(1, 4).Select(t => scores.GetTeamKills((TCAMultiplayer.Core.MultiplayerTeam)t)).ToArray() : null,
                    feed = scores?.KillFeed.Select(e => JObject.FromObject(e)).ToArray()
                },
                events = new { completionNotifications = _consistencyCampaignCompletions, objectivesCompleted = _consistencyCampaignObjectives,
                    objectivesFailed = _consistencyCampaignFailures, missionSuccess = _consistencyCampaignSuccessEvents, missionFailure = _consistencyCampaignFailEvents }
            };
        }

        // Passive diagnostics only: never invoke an adapter, JoinBaselineApplied,
        // IsVerified, an allocation factory, or a terminal cleanup method here.
        private static object ConsistencyCampaignTerminal(object entities, object state, uint entity)
        {
            var table = Read(entities, "_terminalClientReplicas") as IDictionary;
            object receipt = table?[entity];
            object packet = Read(receipt, "Packet");
            var spawner = Read(entities, "_spawner");
            var spawned = (Read(spawner, "_campaignAircraft") as IDictionary)?[entity] as Component;
            var reverse = Read(entities, "_clientAircraftByInstance") as IDictionary;
            var reverseOwned = new List<object>();
            if (reverse != null)
                foreach (DictionaryEntry item in reverse)
                    if (Convert.ToUInt32(item.Value) == entity)
                        reverseOwned.Add(ConsistencyCampaignTerminalBody(item.Key as Component));
            return new {
                available = table != null, present = receipt != null,
                identity = ConsistencyCampaignIdentity(receipt),
                packet = packet == null ? null : new {
                    entity = Read(packet, "EntityId"), sequence = Read(packet, "SequenceNumber"),
                    type = Read(packet, "EntityType"), data = Read(packet, "DataName"),
                    faction = Read(packet, "FactionName"), coalition = Read(packet, "Coalition"),
                    alive = Read(packet, "IsAlive"), destroyed = Read(packet, "Destroyed") },
                ownsAircraft = Read(receipt, "OwnsAircraft"), ownsVehicle = Read(receipt, "OwnsVehicle"),
                vehicleDiscoveryPending = Read(receipt, "VehicleDiscoveryPending"),
                aircraft = ConsistencyCampaignTerminalBody(Read(receipt, "Aircraft") as Component),
                vehicle = ConsistencyCampaignTerminalBody(Read(receipt, "Vehicle") as Component),
                stateAircraft = ConsistencyCampaignTerminalBody(Read(state, "Aircraft") as Component),
                stateVehicle = ConsistencyCampaignTerminalBody(Read(state, "Vehicle") as Component),
                boundVehicle = ConsistencyCampaignTerminalBody(Read(state, "BoundVehicle") as Component),
                spawnerAircraft = ConsistencyCampaignTerminalBody(spawned), reverseOwnedAircraft = reverseOwned,
                stateDestroyed = Read(state, "IsDestroyed")
            };
        }

        private static object ConsistencyCampaignTerminalBody(Component native)
        {
            bool absent = native == null;
            var primary = absent ? null : Read(native, "Damage") as Damageable;
            return new {
                referenceNull = ReferenceEquals(native, null), unityNull = absent,
                instance = ConsistencyCampaignInstance(native), root = absent ? 0 : native.gameObject.GetInstanceID(),
                active = !absent && native.gameObject.activeInHierarchy,
                enabled = !absent && native is Behaviour behaviour ? (bool?)behaviour.enabled : null,
                target = absent ? null : ConsistencyCampaignTargetSnapshot(ConsistencyCampaignTarget(native)),
                primaryDamage = primary == null ? null : new {
                    instance = primary.GetInstanceID(), hp = primary.HitPoints, destroyed = primary.IsDestroyed,
                    owner = ConsistencyCampaignInstance(primary.GetComponentInParent<JVehicle2>()) },
                puppets = absent ? null : native.GetComponentsInChildren<Behaviour>(true)
                    .Where(p => p != null && p.GetType().FullName == "TCAMultiplayer.Sync.CampaignVehiclePuppetController")
                    .Select(p => new { instance = p.GetInstanceID(), enabled = p.enabled,
                        vehicle = ConsistencyCampaignInstance(Read(p, "_vehicle") as Object) }).ToArray(),
                navigation = absent ? null : native.GetComponentsInChildren<Component>(true)
                    .Where(c => c != null && c.GetType().FullName == "UnityEngine.AI.NavMeshAgent")
                    .Select(c => new { instance = c.GetInstanceID(), enabled = c is Behaviour b ? (bool?)b.enabled : null }).ToArray()
            };
        }

        private object ConsistencyCampaignReadiness(GameSession session, object replication, object[] records, IDictionary views)
        {
            object baseline = Read(replication, "_joinBaseline"), scope = Read(baseline, "Scope");
            object world = Read(replication, "World");
            var ended = new HashSet<ulong>((Read(world, "_ended") as IEnumerable)?.Cast<object>()
                .Select(Convert.ToUInt64) ?? Enumerable.Empty<ulong>());
            var expected = new HashSet<ulong>((Read(world, "_expected") as IEnumerable)?.Cast<object>()
                .Select(Convert.ToUInt64) ?? Enumerable.Empty<ulong>());
            bool hasInventory = Read(world, "_hasInventory") is bool has && has;
            ulong highWater = Convert.ToUInt64(Read(world, "_highWater") ?? 0UL);
            var byId = records.ToDictionary(r => Convert.ToUInt64(Read(r, "Id")));
            var lobby = Read(_runner, "_lobby") ?? Read(_runner, "_lobbyManager");
            return new {
                baselinePresent = baseline != null, baselineIdentity = ConsistencyCampaignIdentity(baseline),
                session = Read(scope, "Session"), match = Read(scope, "Match"),
                sequence = Read(baseline, "Sequence"), highWater = Read(baseline, "HighWater"),
                hasClock = Read(Read(replication, "_inputs"), "HasClock"),
                operation = Read(lobby, "_joinOperation"), readySent = Read(lobby, "_joinReadySent"),
                state = session.StateMachine.CurrentState.ToString(),
                items = (Read(baseline, "Objects") as IEnumerable)?.Cast<object>().Select(item => {
                    ulong id = Convert.ToUInt64(Read(item, "Id"));
                    byId.TryGetValue(id, out var record);
                    object view = views?[id], application = Read(view, "Application");
                    return new {
                        id, version = Read(item, "Version"),
                        retired = ended.Contains(id) || (hasInventory && id <= highWater && !expected.Contains(id) && record == null),
                        recordPresent = record != null, recordVersion = Read(record, "Version"),
                        kind = Read(record, "Kind")?.ToString(), owner = Read(record, "Owner"),
                        life = Read(record, "Life"), session = Read(Read(record, "Scope"), "Session"),
                        match = Read(Read(record, "Scope"), "Match"),
                        damageActor = record != null && Read(record, "Kind")?.ToString() == "Damage"
                            ? Read(ConsistencyCampaignDecodeDamage(replication, record), "Actor") : null,
                        viewPresent = view != null, appliedVersion = Read(view, "AppliedVersion"),
                        viewRecordId = Read(Read(view, "Record"), "Id"), viewRecordVersion = Read(Read(view, "Record"), "Version"),
                        verifiedVersion = Read(application, "VerifiedVersion"), pending = Read(application, "Pending"),
                        deferred = Read(application, "Deferred")
                    };
                }).ToArray()
            };
        }

        private static object ConsistencyCampaignStores(Component native)
        {
            if (native is UniAircraft aircraft)
                return new { kind = "aircraft", gunAmmo = aircraft.FireControl?.Gun?.Ammo,
                    flares = aircraft.Countermeasures?.GetFlareCount(), chaff = aircraft.Countermeasures?.GetChaffAmmo(),
                    stations = aircraft.Stores?.StationToLaunchers.Select(p => new { station = p.Key,
                        count = p.Value.LoadedWeaponCount, type = p.Value.PeekNextWeapon()?.Data?.Name ?? p.Value.LoadedWeaponName }).ToArray() };
            if (native is JVehicle2 vehicle)
                return new { kind = "vehicle", turrets = vehicle.Turrets?.Select((t, i) => new {
                    index = i, identity = ConsistencyCampaignIdentity(t), gunAmmo = t != null ? t.Gun?.Ammo : null,
                    launcherIdentity = t != null ? ConsistencyCampaignIdentity(t.Launcher) : 0,
                    missiles = t != null ? Read(Read(t.Launcher, "Missiles"), "Count") : null,
                    radar = t != null ? ConsistencyCampaignInstance(Read(t.Targeting, "Radar") as Object) : 0,
                    radarActive = t != null ? Read(Read(t.Targeting, "Radar"), "IsActive") : null
                }).ToArray() };
            return null;
        }

        private static object ConsistencyCampaignTargetSnapshot(Target target)
        {
            if (target == null) return null;
            Component owner = target.GetComponentInParent<UniAircraft>();
            if (owner == null) owner = target.GetComponentInParent<JVehicle2>();
            return new { instance = target.GetInstanceID(), name = target.name, faction = target.Faction,
                coalition = (byte)target.Coalition, destroyed = target.IsDestroyed, data = target.DataName,
                owner = ConsistencyCampaignInstance(owner), active = target.gameObject.activeInHierarchy };
        }

        private static IEnumerable<object> ConsistencyCampaignRecords(object replication) =>
            (Read(Read(replication, "World"), "Objects") as IDictionary)?.Values.Cast<object>() ?? Enumerable.Empty<object>();

        private static bool ConsistencyCampaignIsActor(object record) =>
            Read(record, "Kind")?.ToString() == "Vehicle" || Read(record, "Kind")?.ToString() == "CampaignAircraft";

        private static object ConsistencyCampaignActorRecord(object replication, uint entity) =>
            ConsistencyCampaignRecords(replication).Single(r => ConsistencyCampaignIsActor(r)
                && PacketSerializer.DeserializeCampaignEntityState((byte[])Read(r, "Payload")).EntityId == entity);

        private static object ConsistencyCampaignClientState(object entities, uint entity) =>
            (Read(entities, "_clientVehicles") as IDictionary)?[entity] ?? (Read(entities, "_clientAircraft") as IDictionary)?[entity];

        private static Component ConsistencyCampaignNative(CampaignEntityStateManager entities, object state, uint entity)
        {
            // Prefer the manager's actual published pointer, including a deliberately broken binding.
            var vehicle = entities?.GetVehicle(entity);
            if (vehicle != null) return vehicle;
            var aircraft = Read(state, "Aircraft") as UniAircraft ?? entities?.GetAircraft(entity);
            if (aircraft != null) return aircraft;
            var target = entities?.GetTarget(entity);
            return target != null ? target.GetComponentInParent<UniAircraft>() : null;
        }

        private static Target ConsistencyCampaignTarget(Component native) => native != null ? Read(native, "Target") as Target : null;

        private static object ConsistencyCampaignRecord(object record, IDictionary views)
        {
            ulong id = Convert.ToUInt64(Read(record, "Id"));
            object view = views?[id], receipt = Read(view, "Application");
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash((byte[])Read(record, "Payload"))).Replace("-", "").ToLowerInvariant();
            return new { id, version = Read(record, "Version"), owner = Read(record, "Owner"), life = Read(record, "Life"),
                kind = Read(record, "Kind")?.ToString(), payloadHash = hash,
                viewPresent = view != null, native = ConsistencyCampaignInstance(Read(view, "Native") as Object),
                viewRecordId = Read(Read(view, "Record"), "Id"), viewRecordVersion = Read(Read(view, "Record"), "Version"),
                appliedVersion = Read(view, "AppliedVersion"), application = new { available = receipt != null,
                    verifiedVersion = Read(receipt, "VerifiedVersion"), pending = Read(receipt, "Pending"), deferred = Read(receipt, "Deferred"),
                    checks = Read(receipt, "Checks"), mismatches = Read(receipt, "Mismatches"), repairs = Read(receipt, "Repairs"),
                    lastAttemptVersion = Read(receipt, "LastAttemptVersion"),
                    verifiedAt = Read(receipt, "VerifiedAt"), failureSince = Read(receipt, "FailureSince") } };
        }

        private static object ConsistencyCampaignDecodeDamage(object replication, object record)
        {
            var type = replication.GetType().Assembly.GetType("TCAMultiplayer.Protocol.WorldDamageState", true);
            return type.GetMethod("Deserialize", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Invoke(null, new object[] { Read(record, "Payload") });
        }

        private static IEnumerable<object> ConsistencyCampaignDamageRecords(object replication, ulong actor) =>
            ConsistencyCampaignRecords(replication).Where(r => Read(r, "Kind")?.ToString() == "Damage"
                && Convert.ToUInt64(Read(ConsistencyCampaignDecodeDamage(replication, r), "Actor")) == actor);

        private static object[] ConsistencyCampaignExpectedParts(object replication, object record) =>
            (Read(ConsistencyCampaignDecodeDamage(replication, record), "Parts") as IEnumerable)?.Cast<object>()
                .Select(p => (object)new { key = Read(p, "Key"), hp = Read(p, "Hp"), destroyed = Read(p, "Destroyed"), detached = Read(p, "Detached") }).ToArray();

        private static string ConsistencyCampaignPartKey(Transform root, Damageable part)
        {
            var path = new List<string>();
            for (var t = part.transform; t != root && t != null; t = t.parent) path.Add(t.name + "[" + t.GetSiblingIndex() + "]");
            path.Reverse();
            return string.Join("/", path) + "#" + Array.IndexOf(part.GetComponents<Damageable>(), part);
        }

        private static int ConsistencyCampaignInstance(Object value) => value != null ? value.GetInstanceID() : 0;
        private static int ConsistencyCampaignIdentity(object value) => ReferenceEquals(value, null) ? 0 : RuntimeHelpers.GetHashCode(value);

        private static MemberInfo ConsistencyCampaignMember(object target, string name)
        {
            for (var type = target?.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, Members | BindingFlags.DeclaredOnly);
                if (field != null) return field;
                var property = type.GetProperty(name, Members | BindingFlags.DeclaredOnly);
                if (property != null) return property;
            }
            return null;
        }

        private static void ConsistencyCampaignWrite(object target, string name, object value)
        {
            var member = ConsistencyCampaignMember(target, name);
            if (member is FieldInfo field) { field.SetValue(target, value); return; }
            if (member is PropertyInfo property && property.GetSetMethod(true) != null)
            { property.GetSetMethod(true).Invoke(target, new[] { value }); return; }
            throw new MissingMemberException(target?.GetType().FullName, name);
        }

        private void ConsistencyCampaignObserveEvents(GameSession session, CampaignPvEManager manager)
        {
            if (ReferenceEquals(session, _consistencyCampaignObservedSession) && session.MatchId == _consistencyCampaignObservedMatch
                && ReferenceEquals(manager, _consistencyCampaignObservedManager)) return;
            ConsistencyCampaignDetachObservers();
            _consistencyCampaignObservedSession = session; _consistencyCampaignObservedManager = manager;
            _consistencyCampaignObservedMatch = session.MatchId;
            _consistencyCampaignCompletions = _consistencyCampaignObjectives = _consistencyCampaignFailures = 0;
            _consistencyCampaignSuccessEvents = _consistencyCampaignFailEvents = 0;
            _consistencyCampaignBodies.Clear(); _consistencyCampaignTransitions.Clear();
            _consistencyCampaignTransitionOverflow = _consistencyCampaignTransitionErrors = 0;
            session.OnStateChanged += ConsistencyCampaignStateChanged;
            manager.OnMissionCompleted += ConsistencyCampaignCompleted;
            MissionEvents.OnArenaObjectiveComplete += ConsistencyCampaignObjectiveCompleted;
            MissionEvents.OnArenaObjectiveFailed += ConsistencyCampaignObjectiveFailed;
            MissionEvents.OnArenaSuccess += ConsistencyCampaignMissionSuccess;
            MissionEvents.OnArenaFail += ConsistencyCampaignMissionFailure;
        }

        private bool ConsistencyCampaignObserverCurrent() => ReferenceEquals(Read(_runner, "_activeSession"), _consistencyCampaignObservedSession)
            && _consistencyCampaignObservedSession != null && _consistencyCampaignObservedSession.MatchId == _consistencyCampaignObservedMatch;
        private void ConsistencyCampaignCompleted(bool _) { if (ConsistencyCampaignObserverCurrent()) _consistencyCampaignCompletions++; }
        private void ConsistencyCampaignObjectiveCompleted(ArenaObjective _) { if (ConsistencyCampaignObserverCurrent()) _consistencyCampaignObjectives++; }
        private void ConsistencyCampaignObjectiveFailed(ArenaObjective _) { if (ConsistencyCampaignObserverCurrent()) _consistencyCampaignFailures++; }
        private void ConsistencyCampaignMissionSuccess(ArenaCompleteEvent _) { if (ConsistencyCampaignObserverCurrent()) _consistencyCampaignSuccessEvents++; }
        private void ConsistencyCampaignMissionFailure(ArenaCompleteEvent _) { if (ConsistencyCampaignObserverCurrent()) _consistencyCampaignFailEvents++; }

        private void ConsistencyCampaignRememberBody(uint entity, Component native)
        {
            if (native == null || _consistencyCampaignBodies.Any(b => b.Entity == entity && ReferenceEquals(b.Component, native))) return;
            _consistencyCampaignBodies.Add(new CampaignBodyObservation { Entity = entity, Component = native,
                Root = native.gameObject, ComponentId = native.GetInstanceID(), RootId = native.gameObject.GetInstanceID() });
        }

        private void ConsistencyCampaignStateChanged(GameState before, GameState after)
        {
            if (after == GameState.Loading && ReferenceEquals(Read(_runner, "_activeSession"), _consistencyCampaignObservedSession)
                && _consistencyCampaignObservedSession.MatchId != _consistencyCampaignObservedMatch)
            {
                _consistencyCampaignObservedMatch = _consistencyCampaignObservedSession.MatchId;
                _consistencyCampaignBodies.Clear(); _consistencyCampaignTransitions.Clear();
                _consistencyCampaignTransitionOverflow = _consistencyCampaignTransitionErrors = 0;
                _consistencyCampaignCompletions = _consistencyCampaignObjectives = _consistencyCampaignFailures = 0;
                _consistencyCampaignSuccessEvents = _consistencyCampaignFailEvents = 0;
            }
            if (!ConsistencyCampaignObserverCurrent()) return;
            if (_consistencyCampaignTransitions.Count >= 32) { _consistencyCampaignTransitionOverflow++; return; }
            try
            {
                object snapshot = null;
                var replication = Read(_runner, "_world");
                if (replication != null && (after == GameState.CatchingUp || before == GameState.CatchingUp || after == GameState.InGame))
                    snapshot = ConsistencyCampaignSnapshot(_consistencyCampaignObservedSession, replication,
                        _consistencyCampaignObservedManager, new JObject { ["transitionSample"] = true });
                _consistencyCampaignTransitions.Add(new { before = before.ToString(), after = after.ToString(),
                    unscaledTime = Time.unscaledTime, frame = Time.frameCount, snapshot });
            }
            catch (Exception error)
            {
                _consistencyCampaignTransitionErrors++;
                _consistencyCampaignTransitions.Add(new { before = before.ToString(), after = after.ToString(),
                    unscaledTime = Time.unscaledTime, frame = Time.frameCount, error = error.ToString() });
            }
        }

        private void ConsistencyCampaignDetachObservers()
        {
            if (_consistencyCampaignObservedSession != null) _consistencyCampaignObservedSession.OnStateChanged -= ConsistencyCampaignStateChanged;
            if (_consistencyCampaignObservedManager != null) _consistencyCampaignObservedManager.OnMissionCompleted -= ConsistencyCampaignCompleted;
            MissionEvents.OnArenaObjectiveComplete -= ConsistencyCampaignObjectiveCompleted;
            MissionEvents.OnArenaObjectiveFailed -= ConsistencyCampaignObjectiveFailed;
            MissionEvents.OnArenaSuccess -= ConsistencyCampaignMissionSuccess;
            MissionEvents.OnArenaFail -= ConsistencyCampaignMissionFailure;
            _consistencyCampaignObservedManager = null; _consistencyCampaignObservedSession = null;
        }
    }
}
