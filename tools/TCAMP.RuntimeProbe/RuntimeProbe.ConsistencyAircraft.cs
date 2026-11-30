using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Falcon.Damage;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using Falcon.Weapons;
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
    // TEST COPY ONLY. These faults change native presentation, never canonical
    // world records, input sequences, lives, epochs, inventory or authority.
    public sealed partial class RuntimeProbe
    {
        private static UniAircraft _consistencyBrokenPhysicsRoot;
        private static bool AllowConsistencyAircraftPhysics(UniAircraft __instance)
            => !ReferenceEquals(__instance, _consistencyBrokenPhysicsRoot);
        private static JObject ConsistencyObject(params object[] pairs)
        {
            var result = new JObject();
            for (int i = 0; i < pairs.Length; i += 2)
                result[(string)pairs[i]] = pairs[i + 1] == null ? JValue.CreateNull()
                    : pairs[i + 1] is JToken token ? token : JToken.FromObject(pairs[i + 1]);
            return result;
        }

        private static object ConsistencyDecode(string type, object payload)
            => payload == null ? null : AccessTools.Method(typeof(Plugin).Assembly.GetType("TCAMultiplayer.Protocol." + type, true), "Deserialize")
                .Invoke(null, new[] { payload });

        private static void ConsistencySet(object target, string name, object value)
        {
            if (target == null) throw new InvalidOperationException("Native field owner absent: " + name);
            // Backing fields avoid native setters/events turning a test fault
            // into a real player input or an authoritative destruction event.
            var field = AccessTools.Field(target.GetType(), name) ?? AccessTools.Field(target.GetType(), "<" + name + ">k__BackingField");
            if (field == null) throw new MissingFieldException(target.GetType().FullName, name);
            field.SetValue(target, value);
        }

        private static ulong ConsistencyUlong(object value) => value == null ? 0 : Convert.ToUInt64(value);
        private static int ConsistencyId(Object value) => value == null ? 0 : value.GetInstanceID();
        private static JArray ConsistencyRows(object values, Func<object, JObject> row)
            => new JArray((values as IEnumerable)?.Cast<object>().Select(row) ?? Enumerable.Empty<JObject>());

        private static object ConsistencyView(object coordinator, ulong id)
            => Read(coordinator, "_views") is IDictionary views && views.Contains(id) ? views[id] : null;

        private static JObject ConsistencyApplication(object view, object record)
        {
            var application = Read(view, "Application");
            if (application == null) return null; // Exact frozen rev10 has none.
            var version = Read(record, "Version");
            var verified = AccessTools.Method(application.GetType(), "IsVerified", new[] { typeof(uint) });
            return ConsistencyObject("isVerified", verified != null && version != null ? verified.Invoke(application, new[] { version }) : null,
                "verifiedVersion", Read(application, "VerifiedVersion"), "pending", Read(application, "Pending"),
                "deferred", Read(application, "Deferred"), "checks", Read(application, "Checks"),
                "mismatches", Read(application, "Mismatches"), "repairs", Read(application, "Repairs"),
                "lastAttemptVersion", Read(application, "LastAttemptVersion"), "verifiedAt", Read(application, "VerifiedAt"),
                "failureSince", Read(application, "FailureSince"), "nextAttemptAt", Read(application, "NextAttemptAt"));
        }

        private static object ConsistencyActorRecord(object coordinator, ulong peer, uint life)
            => (Read(Read(coordinator, "World"), "Objects") as IDictionary)?.Values.Cast<object>().SingleOrDefault(r =>
                Read(r, "Kind")?.ToString() == "Aircraft" && ConsistencyUlong(Read(r, "Owner")) == peer
                && Convert.ToUInt32(Read(r, "Life")) == life);

        private static JObject ConsistencyCanonicalActor(object record)
        {
            var actor = ConsistencyDecode("WorldActorState", Read(record, "Payload"));
            if (actor == null) return null;
            var result = JObject.FromObject(ActorState(record));
            result["gunInputSequence"] = Read(actor, "GunInputSequence") == null ? JValue.CreateNull() : JToken.FromObject(Read(actor, "GunInputSequence"));
            result["countermeasureInputSequence"] = Read(actor, "CountermeasureInputSequence") == null ? JValue.CreateNull() : JToken.FromObject(Read(actor, "CountermeasureInputSequence"));
            result["releaseInputSequence"] = Read(actor, "ReleaseInputSequence") == null ? JValue.CreateNull() : JToken.FromObject(Read(actor, "ReleaseInputSequence"));
            return result;
        }

        private static JObject ConsistencyDamageRecord(object coordinator, ulong actorId)
        {
            var records = Read(Read(coordinator, "World"), "Objects") as IDictionary;
            if (records == null || actorId == 0) return null;
            foreach (object record in records.Values)
            {
                if (Read(record, "Kind")?.ToString() != "Damage") continue;
                var state = ConsistencyDecode("WorldDamageState", Read(record, "Payload"));
                if (ConsistencyUlong(Read(state, "Actor")) != actorId) continue;
                ulong id = ConsistencyUlong(Read(record, "Id"));
                var view = ConsistencyView(coordinator, id);
                return ConsistencyObject("id", id, "version", Read(record, "Version"), "actor", actorId,
                    "appliedVersion", Read(view, "AppliedVersion"), "application", ConsistencyApplication(view, record),
                    "parts", ConsistencyRows(Read(state, "Parts"), p => ConsistencyObject("key", Read(p, "Key"),
                        "hp", Read(p, "Hp"), "destroyed", Read(p, "Destroyed"), "detached", Read(p, "Detached"))));
            }
            return null;
        }

        private static JObject ConsistencyWeapon(UniAircraft aircraft, Munition weapon, int index)
        {
            bool present = weapon != null;
            return ConsistencyObject("index", index, "instance", ConsistencyId(weapon), "present", present,
                "active", present && weapon.gameObject.activeInHierarchy,
                "attached", present && weapon.transform.IsChildOf(aircraft.transform),
                "launched", present ? (object)weapon.IsLaunched : null, "jettisoned", present ? (object)weapon.IsJettisoned : null,
                "exploded", present ? (object)weapon.HasExploded : null, "type", present ? weapon.Data?.Name : null);
        }

        private static JObject ConsistencyStore(UniAircraft aircraft, int station, Launcher launcher)
        {
            var queue = Read(launcher, "Weapons") as IEnumerable;
            var weapons = queue?.Cast<Munition>().Select((w, i) => ConsistencyWeapon(aircraft, w, i)).ToArray() ?? new JObject[0];
            return ConsistencyObject("station", station, "instance", launcher == null ? 0 : RuntimeHelpers.GetHashCode(launcher),
                "type", launcher == null ? null : launcher.LoadedWeaponName,
                "queueCount", launcher == null ? (object)null : launcher.LoadedWeaponCount,
                "queueReadable", queue != null, "orphaned", launcher == null || launcher.GetIsOrphaned(),
                "liveCount", weapons.Count(w => (bool)w["present"] && (bool)w["active"] && (bool)w["attached"]
                    && !(bool)w["launched"] && !(bool)w["jettisoned"] && !(bool)w["exploded"]), "weapons", new JArray(weapons));
        }

        private static string ConsistencyPartKey(Transform root, Damageable damage)
        {
            var path = new List<string>();
            Transform part = damage.transform;
            while (part != null && part != root)
            { path.Add(part.name + "[" + part.GetSiblingIndex() + "]"); part = part.parent; }
            path.Reverse();
            return string.Join("/", path) + "#" + Array.IndexOf(damage.GetComponents<Damageable>(), damage);
        }

        private static JObject ConsistencyPart(UniAircraft aircraft, string key, Damageable damage, WingDamage wing, bool wasWing)
            => ConsistencyObject("key", key, "instance", ConsistencyId(damage), "present", damage != null,
                "hp", damage == null ? (object)null : damage.HitPoints, "destroyed", damage == null ? (object)null : damage.IsDestroyed,
                "wingRequired", wasWing, "wingPresent", wing != null,
                "attached", wing != null && aircraft != null && wing.transform.IsChildOf(aircraft.transform),
                "active", damage != null && damage.gameObject.activeInHierarchy,
                "primary", aircraft != null && ReferenceEquals(damage, aircraft.Damage));

        private static JArray ConsistencyParts(object coordinator, ulong actorId, UniAircraft aircraft)
        {
            // The body table locates original parts; every presence/value below
            // is read from the referenced Unity object, not its cached payload.
            if (Read(coordinator, "_damageBodies") is IDictionary bodies && bodies.Contains(actorId))
                return ConsistencyRows(Read(bodies[actorId], "Parts"), p => ConsistencyPart(aircraft, (string)Read(p, "Key"),
                    Read(p, "Damage") as Damageable, Read(p, "Wing") as WingDamage, (bool?)Read(p, "WasWing") ?? false));
            return aircraft == null ? new JArray() : new JArray(aircraft.GetComponentsInChildren<Damageable>(true)
                .Select(d => ConsistencyPart(aircraft, ConsistencyPartKey(aircraft.transform, d), d, d.GetComponent<WingDamage>(), d.GetComponent<WingDamage>() != null)));
        }

        private JObject ConsistencyRadar(GameSession session, object coordinator, UniAircraft aircraft)
        {
            var radar = aircraft?.Radar;
            if (radar == null) return ConsistencyObject("present", false);
            var target = radar.LockedTarget;
            ulong targetPeer = session.Players.Keys.FirstOrDefault(p => target != null && ReferenceEquals(Aircraft(session, p)?.Target, target));
            ulong targetActor = Read(coordinator, "_targetIds") is IDictionary ids && target != null && ids.Contains(target)
                ? ConsistencyUlong(ids[target]) : 0;
            var lockTime = Read(radar, "lastLockTime");
            return ConsistencyObject("present", true, "instance", RuntimeHelpers.GetHashCode(radar), "active", radar.IsActive,
                "enabled", null, "ownerInstance", ConsistencyId(radar.OwnTarget), "targetInstance", ConsistencyId(target),
                "targetPeer", targetPeer, "targetActor", targetActor, "lastLockTime", lockTime,
                "lockAge", lockTime == null ? (object)null : Time.time - Convert.ToSingle(lockTime),
                "activeRegistrations", Radar.ActiveRadars.Count(r => ReferenceEquals(r, radar)),
                "lockedRegistration", target != null && Radar.RadarLocked.TryGetValue(target, out var locked) && locked.Contains(radar),
                "trackingRegistration", target != null && Radar.RadarTracking.TryGetValue(target, out var tracking) && tracking.Contains(radar),
                "detected", target != null && radar.DetectedTargets.Contains(target),
                "threatCount", aircraft?.ThreatWarning?.GetNumberOfLockedThreats());
        }

        private JObject ConsistencyNative(GameSession session, object coordinator, ulong peer, ulong actorId)
        {
            var aircraft = Aircraft(session, peer);
            var result = ConsistencyObject("present", aircraft != null, "instance", ConsistencyId(aircraft),
                "parts", ConsistencyParts(coordinator, actorId, aircraft));
            if (aircraft == null) return result;
            var origin = Read(_runner, "_originService") as FloatingOriginService;
            double x = 0, y = 0, z = 0;
            origin?.LocalToAbsolute(aircraft.transform.position, out x, out y, out z);
            var control = aircraft.FireControl;
            var groups = control?.GetAllWeaponGroups();
            result.Merge(ConsistencyObject("enabled", aircraft.enabled, "type", aircraft.Data?.Name,
                "targetInstance", ConsistencyId(aircraft.Target),
                "loadout", aircraft.Stores?.LastLoadoutName, "gunAmmo", control?.Gun?.Ammo,
                "gunDefaultBullet", control?.Gun?.GunData?.Bullet,
                "gunDefaultBulletResolved", string.IsNullOrEmpty(control?.Gun?.GunData?.Bullet) ? null
                    : Falcon.GameDataBullets.GetByName(control.Gun.GunData.Bullet)?.Name,
                "flares", aircraft.Countermeasures?.GetFlareCount(), "chaff", aircraft.Countermeasures?.GetChaffAmmo(),
                "fuelKg", aircraft.Fuel?.GetTotalFuelWeightKg(), "fuelDrainKgps", aircraft.FuelDrainRateKgps,
                "belt", BeltSnapshot(control?.Gun),
                "beltSelection", aircraft.Stores?.LastAmmoBeltName,
                "position", Coordinates(aircraft.transform.position), "absolutePosition", new[] { x, y, z },
                "rotation", new[] { aircraft.transform.rotation.x, aircraft.transform.rotation.y, aircraft.transform.rotation.z, aircraft.transform.rotation.w },
                "velocity", aircraft.Rigidbody == null ? null : Coordinates(aircraft.Rigidbody.velocity),
                "stores", new JArray(aircraft.Stores?.StationToLaunchers?.Select(p => ConsistencyStore(aircraft, p.Key, p.Value)) ?? Enumerable.Empty<JObject>()),
                "selection", ConsistencyObject("weapon", control?.GetActiveWeapon()?.Data?.Name,
                    "station", control?.GetSelectedLauncher()?.StationNumber, "groupIndex", Read(control, "selectedGroupIndex"),
                    "groups", new JArray(groups?.Select(g => ConsistencyObject("name", g?.Name,
                        "stations", g?.Launchers?.Select(l => l == null ? -1 : l.StationNumber).ToArray())) ?? Enumerable.Empty<JObject>())),
                "radar", ConsistencyRadar(session, coordinator, aircraft)));
            return result;
        }

        private static JArray ConsistencyPredictions(object coordinator, string table)
        {
            var values = Read(coordinator, table) as IDictionary;
            return new JArray(values?.Values.Cast<object>().Select(p => ConsistencyObject("life", Read(p, "Life"),
                "epoch", Read(Read(p, "State"), "Epoch"), "request", Read(Read(p, "State"), "Request"))) ?? Enumerable.Empty<JObject>());
        }

        private static object ConsistencyReadiness(object coordinator, string method)
            => AccessTools.Method(coordinator.GetType(), method, Type.EmptyTypes)?.Invoke(coordinator, new object[0]);

        private static JArray ConsistencyConfirmations(object coordinator, ulong peer, uint life)
        {
            var records = Read(Read(coordinator, "World"), "Objects") as IDictionary;
            var result = new JArray();
            if (records == null) return result;
            foreach (object record in records.Values)
            {
                string kind = Read(record, "Kind")?.ToString();
                if ((kind != "Bullet" && kind != "Countermeasure" && kind != "Munition")
                    || ConsistencyUlong(Read(record, "Owner")) != peer || Convert.ToUInt32(Read(record, "Life")) != life) continue;
                object motion = ConsistencyDecode("WorldMotionState", Read(record, "Payload"));
                if (motion == null) continue;
                result.Add(ConsistencyObject("id", Read(record, "Id"), "kind", kind, "owner", peer, "life", life,
                    "epoch", Read(motion, "Epoch"), "request", Read(motion, "Request"), "source", Read(motion, "Source")));
            }
            return result;
        }

        private JObject ConsistencyAircraftState(GameSession session, ulong peer)
        {
            if (session == null || session.GetPlayer(peer) == null) throw new InvalidOperationException("Real session peer absent");
            var player = session.GetPlayer(peer);
            object coordinator = Read(_runner, "_world") ?? throw new InvalidOperationException("World adapter absent");
            object record = ConsistencyActorRecord(coordinator, peer, player.LifeId);
            ulong id = ConsistencyUlong(Read(record, "Id"));
            var view = ConsistencyView(coordinator, id);
            object coverage = Read(coordinator, "_nativeInputCoverage");
            var score = Read(_runner, "_scoreTracker") as ScoreTracker;
            var views = Read(coordinator, "_views") as IDictionary;
            return ConsistencyObject("session", session.SessionId, "match", session.MatchId, "peer", peer, "isHost", session.IsHost,
                "networkVersion", typeof(Plugin).Assembly.GetType("TCAMultiplayer.Core.PluginMetadata", true)
                    .GetField("NetworkVersion", BindingFlags.Static | BindingFlags.Public)?.GetRawConstantValue(),
                "pluginModule", typeof(Plugin).Assembly.ManifestModule.ModuleVersionId,
                "local", session.LocalPeerId, "life", player.LifeId, "epoch", Read(player, "LoadoutEpoch"),
                "selectedAircraft", player.SelectedAircraft, "selectedLoadout", player.SelectedLoadout,
                "actorId", id, "acceptedVersion", Read(record, "Version"), "appliedVersion", Read(view, "AppliedVersion"),
                "nativeLoadoutEpoch", Read(view, "NativeLoadoutEpoch"), "viewNativeInstance", ConsistencyId(Read(view, "Native") as Object),
                "application", ConsistencyApplication(view, record), "realtime", Time.realtimeSinceStartup,
                "unscaledTime", Time.unscaledTime, "time", Time.time, "frame", Time.frameCount,
                "canonical", ConsistencyObject("actor", ConsistencyCanonicalActor(record), "damage", ConsistencyDamageRecord(coordinator, id)),
                "native", ConsistencyNative(session, coordinator, peer, id),
                "scores", ConsistencyObject("players", new JArray(session.Players.Values.Select(p => ConsistencyObject(
                    "peer", p.PeerId, "kills", p.Kills, "deaths", p.Deaths, "assists", p.Assists))),
                    "teams", score == null ? null : Enumerable.Range(1, 4).Select(t => score.GetTeamKills((MultiplayerTeam)t)).ToArray()),
                "readiness", ConsistencyObject("joinBaselinePresent", Read(coordinator, "_joinBaseline") != null,
                    "joinBaselineApplied", ConsistencyReadiness(coordinator, "JoinBaselineApplied"),
                    "localAircraftRestored", ConsistencyReadiness(coordinator, "LocalAircraftRestored"), "phase", session.StateMachine.CurrentState.ToString(),
                    "viewCount", views?.Count, "nativeCount", Read(coordinator, "NativeObjectCount"),
                    "nativeCountIsBindingCount", true, "liveAircraftCount", session.Players.Keys.Count(p => Aircraft(session, p) != null),
                    "pendingViews", views == null ? (object)null : views.Values.Cast<object>().Count(v => (bool?)Read(Read(v, "Application"), "Pending") == true)),
                "input", ConsistencyObject("coverage", coverage == null ? null : ConsistencyObject(
                    "session", Read(Read(coverage, "_scope"), "Session"), "match", Read(Read(coverage, "_scope"), "Match"),
                    "life", Read(coverage, "_life"), "epoch", Read(coverage, "_epoch"), "gun", Read(coverage, "_gun"),
                    "countermeasure", Read(coverage, "_countermeasure"), "release", Read(coverage, "_release")),
                    "predictedBullets", ConsistencyPredictions(coordinator, "_predictedBullets"),
                    "predictedCountermeasures", ConsistencyPredictions(coordinator, "_predictedCountermeasures"),
                    "predictedMunitions", ConsistencyPredictions(coordinator, "_predictedMunitions"),
                    "confirmedRecords", ConsistencyConfirmations(coordinator, peer, player.LifeId)),
                "boundary", "Native fields and exact accepted world record; receipts are diagnostics, not native proof");
        }

        private object ConsistencyAircraft(GameSession session, JObject command)
        {
            ulong peer = (ulong?)command["peer"] ?? session?.LocalPeerId ?? 0;
            string op = (string)command["op"] ?? "status";
            if (op == "status") return ConsistencyAircraftState(session, peer);
            if (op == "exercise")
            {
                if (!_silent || !_holdAircraft || session == null || session.IsHost || peer != session.LocalPeerId)
                    throw new InvalidOperationException("Exercise only the real isolated client owner's native controls");
                ConsistencyExpireHold();
                if (!_consistencyHolding || _consistencyHoldPeer != peer || _consistencyHoldSession != session.SessionId
                    || _consistencyHoldMatch != session.MatchId || _consistencyHoldLife != session.GetLocalPlayer().LifeId)
                    throw new InvalidOperationException("Arm this live owner's actor-budget hold before the causal native exercise");
                string nativeAction = (string)command["nativeAction"];
                if (nativeAction != "gun_once" && nativeAction != "countermeasure" && nativeAction != "release")
                    throw new ArgumentException("Only existing native gun_once/countermeasure/release actions may be observed");
                var nativeCommand = (JObject)command.DeepClone();
                nativeCommand["action"] = nativeAction;
                var beforeInput = ConsistencyAircraftState(session, peer);
                object response = Execute(nativeCommand);
                return ConsistencyObject("before", beforeInput, "nativeAction", nativeAction, "nativeResponse", response,
                    "after", ConsistencyAircraftState(session, peer),
                    "boundary", "Existing native action and immediate same-command readback before another network dispatch; no fabricated input or authority packet");
            }
            if (op != "inject") throw new ArgumentException("Unknown aircraft consistency operation");
            if (!_silent || !_holdAircraft || session == null || session.IsHost)
                throw new InvalidOperationException("Native corruption requires the silent held real client; no host authority mutation");
            var before = ConsistencyAircraftState(session, peer);
            if ((ulong)before["actorId"] == 0 || before["canonical"]["actor"]?.Type == JTokenType.Null)
                throw new InvalidOperationException("Accepted aircraft required");
            if ((bool?)before["canonical"]["actor"]?["alive"] != true || (uint)before["life"] == 0
                || !session.GetPlayer(peer).IsAlive || session.GetPlayer(peer).IsAwaitingRespawn)
                throw new InvalidOperationException("Fault injection requires this exact living authoritative aircraft life");
            var aircraft = Aircraft(session, peer) ?? throw new InvalidOperationException("Native aircraft absent");
            string component = (string)command["component"];
            string mode = (string)command["mode"] ?? (component == "damage" ? "hp" : component == "belt" ? "cursor" : component == "radar" ? "registration" : "all");
            if (peer == session.LocalPeerId && (component == "part" || component == "replica" || (component == "damage" && mode == "destroyed"))
                && (bool?)command["allowOwner"] != true)
                throw new InvalidOperationException("Destructive owner faults require explicit allowOwner and parent repair seam");
            var injection = ConsistencyObject("component", component, "mode", mode, "nativeInstance", aircraft.GetInstanceID(),
                "disabledForSafety", false, "authorityMutated", false);
            switch (component)
            {
                case "ammo":
                    if (mode != "all" && mode != "gun" && mode != "countermeasure") throw new ArgumentException("Unknown ammo fault");
                    if (mode != "countermeasure" && aircraft.FireControl?.Gun == null) throw new InvalidOperationException("Native gun absent");
                    if (mode != "gun" && aircraft.Countermeasures == null) throw new InvalidOperationException("Native countermeasures absent");
                    if (mode != "countermeasure")
                    {
                        var gun = aircraft.FireControl?.Gun ?? throw new InvalidOperationException("Native gun absent");
                        gun.Ammo = gun.Ammo == 0 ? 1 : gun.Ammo - 1;
                    }
                    if (mode != "gun")
                    {
                        var cm = aircraft.Countermeasures ?? throw new InvalidOperationException("Native countermeasures absent");
                        ConsistencySet(cm, "flareAmmo", cm.GetFlareCount() == 0 ? 1 : cm.GetFlareCount() - 1);
                        ConsistencySet(cm, "chaffAmmo", cm.GetChaffAmmo() == 0 ? 1 : cm.GetChaffAmmo() - 1);
                    }
                    break;
                case "store":
                    var launchers = aircraft.Stores?.StationToLaunchers ?? throw new InvalidOperationException("Native launchers absent");
                    var candidates = launchers.Where(p => ((Read(p.Value, "Weapons") as IEnumerable)?.Cast<Munition>() ?? Enumerable.Empty<Munition>())
                        .Any(w => w != null && w.gameObject.activeInHierarchy && !w.IsLaunched && !w.HasExploded)).ToArray();
                    var station = command["station"] == null ? candidates.First().Key : (int)command["station"];
                    var launcher = launchers[station];
                    var weapon = ((IEnumerable)Read(launcher, "Weapons")).Cast<Munition>().First(w => w != null && w.gameObject.activeInHierarchy && !w.IsLaunched && !w.HasExploded);
                    injection["station"] = station; injection["weaponInstance"] = weapon.GetInstanceID();
                    injection["queueCount"] = launcher.LoadedWeaponCount;
                    weapon.gameObject.SetActive(false); // Queue deliberately still holds the actual disabled object.
                    break;
                case "belt":
                    var belt = aircraft.FireControl?.Gun?.AmmoBelt ?? throw new InvalidOperationException("Native belt absent");
                    var rounds = Read(belt, "Data") as List<BulletData> ?? throw new InvalidOperationException("Belt data absent");
                    if (mode == "cursor")
                    {
                        if (rounds.Count < 2) throw new InvalidOperationException("Cursor drift requires a multi-round native belt");
                        ConsistencySet(belt, "Index", ((int)Read(belt, "Index") + 1) % rounds.Count);
                    }
                    else if (mode == "composition")
                    {
                        if (rounds.Count == 0) throw new InvalidOperationException("Belt empty");
                        // Change list length using known valid bullet data; never poison
                        // native gun iteration with a null or mutate shared BulletData.
                        var changed = new List<BulletData>(rounds); changed.Add(rounds[0]);
                        ConsistencySet(belt, "Data", changed);
                    }
                    else throw new ArgumentException("Unknown belt fault");
                    break;
                case "radar":
                    if (peer == session.LocalPeerId) throw new InvalidOperationException("Owner radar is an input source, use remote radar faults");
                    var radar = aircraft.Radar ?? throw new InvalidOperationException("Native radar absent");
                    if (mode == "registration")
                    {
                        if (!Radar.ActiveRadars.Any(r => ReferenceEquals(r, radar))
                            && !(radar.LockedTarget != null && Radar.RadarLocked.TryGetValue(radar.LockedTarget, out var existing) && existing.Contains(radar)))
                            throw new InvalidOperationException("No native radar registration exists to corrupt");
                        Radar.ActiveRadars.RemoveAll(r => ReferenceEquals(r, radar));
                        if (radar.LockedTarget != null && Radar.RadarLocked.TryGetValue(radar.LockedTarget, out var locked)) locked.Remove(radar);
                    }
                    else if (mode == "active") ConsistencySet(radar, "IsActive", !radar.IsActive);
                    else if (mode == "lock")
                    {
                        if (radar.LockedTarget == null) throw new InvalidOperationException("No native radar lock exists to corrupt");
                        ConsistencySet(radar, "LockedTarget", null);
                    }
                    else throw new ArgumentException("Unknown radar fault");
                    break;
                case "damage":
                    var primary = aircraft.Damage ?? throw new InvalidOperationException("Native primary damage absent");
                    if (mode == "hp")
                    {
                        int hp = (int?)command["hp"] ?? (primary.HitPoints > 7 ? primary.HitPoints - 7 : primary.HitPoints + 1);
                        if (hp <= 0 || hp > 10000000 || hp == primary.HitPoints) throw new ArgumentOutOfRangeException("hp");
                        primary.HitPoints = hp;
                    }
                    else if (mode == "destroyed")
                    {
                        if (peer == session.LocalPeerId)
                        { _consistencyBrokenPhysicsRoot = aircraft; injection["fixedUpdateHeldForSafety"] = true; }
                        else { aircraft.enabled = false; injection["disabledForSafety"] = true; }
                        ConsistencySet(primary, "IsDestroyed", !primary.IsDestroyed);
                    }
                    else throw new ArgumentException("Unknown damage fault");
                    break;
                case "part":
                    var required = ((JArray)before["canonical"]["damage"]?["parts"] ?? throw new InvalidOperationException("Canonical damage absent"))
                        .Where(p => !(bool)p["destroyed"] && !(bool)p["detached"]).Select(p => (string)p["key"]).ToHashSet();
                    var wings = aircraft.GetComponentsInChildren<WingDamage>(true).Where(w => w.GetComponent<Damageable>() != null
                        && w.GetComponent<Damageable>() != aircraft.Damage && w.transform != aircraft.transform
                        && !aircraft.Damage.transform.IsChildOf(w.transform)
                        && required.Contains(ConsistencyPartKey(aircraft.transform, w.GetComponent<Damageable>()))).ToArray();
                    string key = (string)command["key"];
                    int index = (int?)command["index"] ?? 0;
                    var wing = key == null ? wings[index] : wings.Single(w => ConsistencyPartKey(aircraft.transform, w.GetComponent<Damageable>()) == key);
                    injection["partKey"] = ConsistencyPartKey(aircraft.transform, wing.GetComponent<Damageable>());
                    injection["partInstance"] = wing.GetInstanceID();
                    // UniAircraft.FixedUpdate keeps native child references. Prevent
                    // an unrelated exception before coordinator Update can audit it.
                    if (peer == session.LocalPeerId)
                    { _consistencyBrokenPhysicsRoot = aircraft; injection["fixedUpdateHeldForSafety"] = true; }
                    else { aircraft.enabled = false; injection["disabledForSafety"] = true; }
                    Object.DestroyImmediate(wing.gameObject);
                    break;
                case "replica":
                    if (peer == session.LocalPeerId && (bool?)command["allowOwner"] != true)
                        throw new InvalidOperationException("Owner loss requires explicit allowOwner and parent repair seam");
                    injection["disabledForSafety"] = true;
                    var coordinator = Read(_runner, "_world");
                    var dependentPeers = session.Players.Keys.Where(p => p != peer && Aircraft(session, p)?.Radar != null
                        && aircraft.Target != null && ReferenceEquals(Aircraft(session, p).Radar.LockedTarget, aircraft.Target)).ToArray();
                    injection["dependentRadarsBefore"] = new JArray(dependentPeers.Select(p => ConsistencyObject(
                        "peer", p, "radar", ConsistencyRadar(session, coordinator, Aircraft(session, p)))));
                    aircraft.enabled = false;
                    Object.DestroyImmediate(aircraft.gameObject);
                    injection["dependentRadarsAfter"] = new JArray(dependentPeers.Select(p => ConsistencyObject(
                        "peer", p, "radar", ConsistencyRadar(session, coordinator, Aircraft(session, p)))));
                    break;
                default: throw new ArgumentException("Unknown native aircraft fault component");
            }
            injection["boundary"] = "Direct native fault without callbacks; disabledForSafety is an explicit test intervention, not a natural engine failure";
            return ConsistencyObject("before", before, "after", ConsistencyAircraftState(session, peer), "injection", injection);
        }

        private sealed class ConsistencyHeldFrame
        {
            internal ulong From, Session, Peer, Id;
            internal uint Match, Life, Version;
            internal byte[] Data;
            internal string Sha256;
            internal JObject Actor;
            internal bool Released;
            internal int Frame;
        }
        // before-02 captured 249 frames during a 4.219s confirmed dwell, then
        // overflowed on release. 1024 covers the bounded <=12s observation plus
        // command/setup/release overhead at the observed 50-70 frames/second.
        // Keep every original frame; byte and elapsed-time bounds are unchanged.
        private const int ConsistencyHoldMaxFrames = 1024, ConsistencyHoldMaxBytes = 1024 * 1024;
        private readonly List<ConsistencyHeldFrame> _consistencyHeld = new List<ConsistencyHeldFrame>();
        private bool _consistencyHolding, _consistencyReplaying;
        private ulong _consistencyHoldPeer, _consistencyHoldSession;
        private uint _consistencyHoldMatch, _consistencyHoldLife;
        private float _consistencyHoldUntil;
        private int _consistencyHoldBytes, _consistencyHoldOverflow, _consistencyHoldExpired, _consistencyReplays;

        private void ConsistencyExpireHold()
        {
            if (_consistencyHolding && Time.realtimeSinceStartup >= _consistencyHoldUntil)
            { _consistencyHolding = false; _consistencyHoldExpired++; }
        }

        private JArray ConsistencyActorInventory(ulong peer)
        {
            var records = Read(Read(Read(_runner, "_world"), "World"), "Objects") as IDictionary;
            if (records == null) throw new InvalidOperationException("Current world inventory absent");
            return new JArray(records.Values.Cast<object>().Where(r => Read(r, "Kind")?.ToString() == "Aircraft"
                && ConsistencyUlong(Read(r, "Owner")) == peer).OrderBy(r => ConsistencyUlong(Read(r, "Id"))).Select(r => {
                    object actor = ConsistencyDecode("WorldActorState", Read(r, "Payload"));
                    return ConsistencyObject("id", Read(r, "Id"), "owner", Read(r, "Owner"), "life", Read(r, "Life"),
                        "version", Read(r, "Version"), "epoch", Read(actor, "LoadoutEpoch"),
                        "session", Read(Read(r, "Scope"), "Session"), "match", Read(Read(r, "Scope"), "Match"));
                }));
        }

        // Parent calls this from Route(ulong fromPeerId, byte[] data), before its
        // general suppression set. Reliability has already ACKed these bytes.
        private bool TryHoldConsistencyPacket(ulong fromPeerId, byte[] data)
        {
            ConsistencyExpireHold();
            if (_consistencyReplaying || !_consistencyHolding || data == null || data.Length == 0
                || data[0] != (byte)PacketType.WorldState) return false;
            var session = Read(_runner, "_activeSession") as GameSession;
            if (session == null || session.IsHost || fromPeerId != 1 || session.SessionId != _consistencyHoldSession
                || session.MatchId != _consistencyHoldMatch) return false;
            object record = AccessTools.Method(typeof(Plugin).Assembly.GetType("TCAMultiplayer.Protocol.WorldCodec", true), "ReadRecord")
                .Invoke(null, new object[] { data });
            if (record == null || Read(record, "Kind")?.ToString() != "Aircraft"
                || ConsistencyUlong(Read(record, "Owner")) != _consistencyHoldPeer
                || Convert.ToUInt32(Read(record, "Life")) != _consistencyHoldLife
                || ConsistencyUlong(Read(Read(record, "Scope"), "Session")) != _consistencyHoldSession
                || Convert.ToUInt32(Read(Read(record, "Scope"), "Match")) != _consistencyHoldMatch) return false;
            if (_consistencyHeld.Count >= ConsistencyHoldMaxFrames || _consistencyHoldBytes + data.Length > ConsistencyHoldMaxBytes)
            { _consistencyHoldOverflow++; _consistencyHolding = false; return false; }
            byte[] captured = (byte[])data.Clone();
            string sha256;
            using (var hash = SHA256.Create()) sha256 = BitConverter.ToString(hash.ComputeHash(captured)).Replace("-", "");
            _consistencyHeld.Add(new ConsistencyHeldFrame { From = fromPeerId, Session = session.SessionId,
                Match = session.MatchId, Peer = _consistencyHoldPeer, Life = _consistencyHoldLife,
                Id = ConsistencyUlong(Read(record, "Id")), Version = Convert.ToUInt32(Read(record, "Version")),
                Actor = ConsistencyCanonicalActor(record), Data = captured, Sha256 = sha256, Frame = Time.frameCount });
            _consistencyHoldBytes += data.Length;
            return true;
        }

        private object ConsistencyHold(GameSession session, JObject command)
        {
            ConsistencyExpireHold();
            string op = (string)command["op"] ?? "status";
            JObject replayBefore = null, replayAfter = null;
            JArray actorRecordsBefore = null, actorRecordsAfter = null;
            if (op == "arm")
            {
                if (!_silent || session == null || session.IsHost) throw new InvalidOperationException("Arm only on the isolated real client");
                if (_consistencyHolding || _consistencyHeld.Count != 0) throw new InvalidOperationException("Clear the previous capture first");
                if (Suppressed.Contains((byte)PacketType.WorldState))
                    throw new InvalidOperationException("Clear broad WorldState suppression before the selective actor hold");
                ulong peer = (ulong?)command["peer"] ?? session.LocalPeerId;
                var player = session.GetPlayer(peer) ?? throw new InvalidOperationException("Current actor owner absent");
                int seconds = (int?)command["seconds"] ?? 15;
                if (seconds < 1 || seconds > 30) throw new ArgumentOutOfRangeException("seconds");
                _consistencyHoldPeer = peer; _consistencyHoldLife = player.LifeId;
                _consistencyHoldSession = session.SessionId; _consistencyHoldMatch = session.MatchId;
                _consistencyHoldUntil = Time.realtimeSinceStartup + seconds; _consistencyHolding = true;
                _consistencyHoldOverflow = _consistencyHoldExpired = _consistencyReplays = 0;
            }
            else if (op == "release" || op == "replay")
            {
                if (session == null) throw new InvalidOperationException("Real router absent");
                if (Suppressed.Contains((byte)PacketType.WorldState))
                    throw new InvalidOperationException("WorldState suppression would discard replay; clear it before release/replay");
                var connection = Read(_runner, "_connection") as ConnectionManager ?? throw new InvalidOperationException("Real connection absent");
                int copies = (int?)command["copies"] ?? 1;
                if (copies < 1 || copies > 2) throw new ArgumentOutOfRangeException("copies");
                int index = (int?)command["index"] ?? 0;
                if (op == "replay" && (index < 0 || index >= _consistencyHeld.Count)) throw new ArgumentOutOfRangeException("index");
                _consistencyHolding = false;
                IEnumerable<ConsistencyHeldFrame> frames = op == "replay" ? new[] { _consistencyHeld[index] } : _consistencyHeld.Where(f => !f.Released).ToArray();
                if ((bool?)command["reverse"] == true) frames = frames.Reverse();
                replayBefore = ConsistencyAircraftState(session, _consistencyHoldPeer);
                actorRecordsBefore = ConsistencyActorInventory(_consistencyHoldPeer);
                _consistencyReplaying = true;
                try
                {
                    foreach (var frame in frames)
                        for (int copy = 0; copy < copies; copy++)
                        { connection.Router.Route(frame.From, (byte[])frame.Data.Clone()); frame.Released = true; _consistencyReplays++; }
                }
                finally { _consistencyReplaying = false; }
                // Same Unity command: a later normal actor update must not hide
                // a transient stale-record acceptance or budget regression.
                replayAfter = ConsistencyAircraftState(session, _consistencyHoldPeer);
                actorRecordsAfter = ConsistencyActorInventory(_consistencyHoldPeer);
            }
            else if (op == "clear")
            {
                _consistencyHolding = false; _consistencyHeld.Clear(); _consistencyHoldBytes = 0;
                _consistencyHoldOverflow = _consistencyHoldExpired = _consistencyReplays = 0;
            }
            else if (op != "status") throw new ArgumentException("Unknown actor frame hold operation");
            // Export actual bytes on release/replay only, without duplicating the
            // entire buffer in every status poll. Index zero plus version extrema
            // preserve first/older/newer provenance even if arrivals are reordered.
            var rawIndices = new HashSet<int>();
            if ((op == "release" || op == "replay") && _consistencyHeld.Count != 0)
            {
                uint firstVersion = _consistencyHeld[0].Version;
                var order = Enumerable.Range(0, _consistencyHeld.Count)
                    .OrderBy(i => unchecked((int)(_consistencyHeld[i].Version - firstVersion))).ToArray();
                rawIndices.Add(0); rawIndices.Add(order[0]);
                uint newestVersion = _consistencyHeld[order[order.Length - 1]].Version;
                rawIndices.Add(order.First(i => _consistencyHeld[i].Version == newestVersion));
                if (op == "replay") rawIndices.Add((int?)command["index"] ?? 0);
            }
            return ConsistencyObject("enabled", _consistencyHolding, "count", _consistencyHeld.Count, "bytes", _consistencyHoldBytes,
                "overflow", _consistencyHoldOverflow, "expired", _consistencyHoldExpired, "replays", _consistencyReplays,
                "secondsRemaining", _consistencyHolding ? Math.Max(0, _consistencyHoldUntil - Time.realtimeSinceStartup) : 0,
                "maxFrames", ConsistencyHoldMaxFrames, "maxBytes", ConsistencyHoldMaxBytes, "maxSeconds", 30,
                "replayBefore", replayBefore, "replayAfter", replayAfter,
                "actorRecordsBefore", actorRecordsBefore, "actorRecordsAfter", actorRecordsAfter,
                "rawFrames", new JArray(rawIndices.OrderBy(i => i).Select(i => ConsistencyObject("index", i,
                    "bytes", _consistencyHeld[i].Data.Length, "sha256", _consistencyHeld[i].Sha256,
                    "base64", Convert.ToBase64String(_consistencyHeld[i].Data)))),
                "frames", new JArray(_consistencyHeld.Select((f, i) => ConsistencyObject("index", i, "from", f.From,
                    "session", f.Session, "match", f.Match, "peer", f.Peer, "life", f.Life, "epoch", f.Actor?["epoch"],
                    "id", f.Id, "version", f.Version, "bytes", f.Data.Length, "sha256", f.Sha256, "frame", f.Frame, "released", f.Released,
                    "gunInputSequence", f.Actor?["gunInputSequence"], "countermeasureInputSequence", f.Actor?["countermeasureInputSequence"],
                    "releaseInputSequence", f.Actor?["releaseInputSequence"]))),
                "boundary", "Original host Aircraft WorldState application bytes held after ACK; actual router replay; no fabricated authority packets");
        }
    }
}
