using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Falcon.Buildings;
using Falcon.Damage;
using Falcon.Targeting;
using Falcon.World;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TCAMP.RuntimeProbe
{
    // TEST ONLY: explicit native corruption, never accepted-world or authority writes.
    // Parent wires Execute: case "consistency_world": return ConsistencyWorld(session, command);
    public sealed partial class RuntimeProbe
    {
        private sealed class ConsistencyBuildingReplacement
        {
            internal ulong Session;
            internal uint Match;
            internal string Key;
            internal GameObject Owner;
            internal Building Building;
            internal Damageable Original;
            internal Dictionary<FieldInfo, object> Fields;
        }
        private ConsistencyBuildingReplacement _consistencyBuildingReplacement;
        private Building _consistencyVisualOwner;
        private GameObject _consistencyHeldVisual;
        private string _consistencyVisualKey;
        private ulong _consistencyVisualSession;
        private uint _consistencyVisualMatch;
        private sealed class CwHeldFrame
        {
            internal byte[] Bytes;
            internal object Record;
            internal float At;
        }
        private readonly List<CwHeldFrame> _cwHeldFrames = new List<CwHeldFrame>();
        private GameSession _cwHoldSession;
        private uint _cwHoldMatch;
        private ulong _cwHoldObject;
        private float _cwHoldUntil;
        private bool _cwHoldEnabled, _cwHoldReplaying;
        private int _cwHoldOverflow, _cwHoldExpired;

        private object ConsistencyWorld(GameSession session, JObject command)
        {
            if (!System.Environment.GetCommandLineArgs().Contains("--tcamp-probe-consistency-world"))
                throw new InvalidOperationException("Requires explicit isolated-test switch --tcamp-probe-consistency-world");
            if (!_silent || !Application.isBatchMode || session == null)
                throw new InvalidOperationException("Requires an established silent batch-mode test session");
            string domain = (string)command["domain"] ?? "scores";
            string op = (string)command["op"] ?? "status";
            if (op != "status" && op != "observe" && op != "candidates"
                && !(domain == "buildings" && op == "inventory") && session.IsHost)
                throw new InvalidOperationException("Test native corruption is CLIENT ONLY; host canonical state is not injectable here");
            switch (domain)
            {
                case "scores": return ConsistencyScores(session, command);
                case "craters": return ConsistencyCraters(session, command);
                case "buildings": return ConsistencyBuildings(session, command);
                case "campaign": return ConsistencyCampaign(session, command);
                case "transient": return ConsistencyTransient(session, command);
                case "terminal-hold": return ConsistencyTerminalHold(session, command);
                default: throw new ArgumentException("Unknown consistency domain: " + domain);
            }
        }

        // Parent adds one Route prefix call before general Suppressed handling:
        // if (_active != null && _active.TryHoldConsistencyWorldPacket(fromPeerId, data)) return false;
        // Actual host application bytes are held after ACK, not fabricated or edited.
        private bool TryHoldConsistencyWorldPacket(ulong fromPeerId, byte[] data)
        {
            if (!_cwHoldEnabled || _cwHoldReplaying || data == null || data.Length == 0 || fromPeerId != 1
                || (data[0] != 110 && data[0] != 113)) return false;
            var session = Read(_runner, "_activeSession") as GameSession;
            if (session == null || session.IsHost || !ReferenceEquals(session, _cwHoldSession) || session.MatchId != _cwHoldMatch)
            { _cwHoldEnabled = false; return false; }
            if (Time.realtimeSinceStartup > _cwHoldUntil) { _cwHoldExpired++; _cwHoldEnabled = false; return false; }
            var codec = typeof(Plugin).Assembly.GetType("TCAMultiplayer.Protocol.WorldCodec", true);
            object decoded = AccessTools.Method(codec, data[0] == 110 ? "ReadRecord" : "ReadRemoval")
                .Invoke(null, new object[] { data });
            if (decoded == null || (ulong)Read(decoded, "Id") != _cwHoldObject) return false;
            var scope = Read(decoded, "Scope");
            if ((ulong)Read(scope, "Session") != session.SessionId || (uint)Read(scope, "Match") != session.MatchId) return false;
            if (data[0] == 110)
            {
                if (Read(decoded, "Kind").ToString() != "Munition") return false;
                object motion = CwDecode("WorldMotionState", decoded);
                if (motion == null || Convert.ToInt32(Read(motion, "Terminal")) == 0) return false;
            }
            if (_cwHeldFrames.Count < 32) _cwHeldFrames.Add(new CwHeldFrame { Bytes = (byte[])data.Clone(),
                Record = data[0] == 110 ? decoded : null, At = Time.realtimeSinceStartup });
            else _cwHoldOverflow++;
            return true;
        }

        private object ConsistencyTerminalHold(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            if (op == "arm")
            {
                if (_cwHoldEnabled || _cwHeldFrames.Count != 0) throw new InvalidOperationException("Clear prior terminal capture first");
                _cwHoldObject = (ulong)command["object"];
                if (!CwRecords("Munition").Any(r => (ulong)Read(r, "Id") == _cwHoldObject))
                    throw new InvalidOperationException("Arm a currently accepted real munition only");
                _cwHoldSession = session; _cwHoldMatch = session.MatchId;
                _cwHoldUntil = Time.realtimeSinceStartup + 60; _cwHoldEnabled = true;
                _cwHoldOverflow = _cwHoldExpired = 0;
            }
            else if (op == "release" || op == "replay")
            {
                if (!ReferenceEquals(session, _cwHoldSession) || session.MatchId != _cwHoldMatch)
                    throw new InvalidOperationException("Held frame does not belong to this current real match");
                var frame = _cwHeldFrames.FirstOrDefault(f => f.Record != null)
                    ?? throw new InvalidOperationException("No actual terminal record was captured");
                _cwHoldReplaying = true;
                try { ((ConnectionManager)Read(_runner, "_connection")).Router.Route(1, (byte[])frame.Bytes.Clone()); }
                finally { _cwHoldReplaying = false; }
                // Keep original removes withheld until explicit clear, for bounded
                // repeated same-record readback and duplicate replay observations.
            }
            else if (op == "clear") { _cwHoldEnabled = false; _cwHeldFrames.Clear(); }
            else if (op != "status") throw new ArgumentException("Unknown terminal-hold op");
            return new { enabled = _cwHoldEnabled, objectId = _cwHoldObject, overflow = _cwHoldOverflow, expired = _cwHoldExpired,
                frames = _cwHeldFrames.Select((f, index) => new { index, type = f.Bytes[0], capturedRealtime = f.At,
                    elapsed = Time.realtimeSinceStartup - f.At, bytes = Convert.ToBase64String(f.Bytes), record = CwRecord(f.Record),
                    motion = CwTerminalMotion(f.Record) }).ToArray(),
                boundary = "Original single-munition terminal/removal application frames after ACK; no canonical state injection or wire-loss claim" };
        }

        private static object CwTerminalMotion(object record)
        {
            if (record == null) return null;
            var state = CwDecode("WorldMotionState", record);
            return new { terminal = Read(state, "Terminal"), effect = Read(state, "Effect"), eventId = Read(state, "Event") };
        }

        private static void CwWrite(object target, string name, object value)
        {
            if (target == null) throw new InvalidOperationException("Missing native target for " + name);
            for (var type = target.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, Members | BindingFlags.DeclaredOnly);
                if (field != null) { field.SetValue(target, value); return; }
                var property = type.GetProperty(name, Members | BindingFlags.DeclaredOnly);
                if (property?.GetSetMethod(true) != null) { property.SetValue(target, value, null); return; }
            }
            throw new MissingMemberException(target.GetType().FullName, name);
        }

        private object[] CwRecords(string kind, string archetype = null)
        {
            var records = Read(Read(Read(_runner, "_world"), "World"), "Objects") as IDictionary;
            if (records == null) throw new InvalidOperationException("Canonical world unavailable");
            return records.Values.Cast<object>().Where(r => (string)Read(r, "Kind")?.ToString() == kind
                && (archetype == null || (string)Read(r, "Archetype") == archetype)).ToArray();
        }

        private static object CwDecode(string typeName, object record)
        {
            if (record == null) return null;
            var type = typeof(Plugin).Assembly.GetType("TCAMultiplayer.Protocol." + typeName, true);
            return AccessTools.Method(type, "Deserialize", new[] { typeof(byte[]) })
                .Invoke(null, new object[] { Read(record, "Payload") });
        }

        private object CwRecord(object record)
        {
            if (record == null) return null;
            ulong id = (ulong)Read(record, "Id");
            var views = Read(Read(_runner, "_world"), "_views") as IDictionary;
            object view = views != null && views.Contains(id) ? views[id] : null;
            object application = Read(view, "Application");
            var receipt = new Dictionary<string, object> { ["available"] = application != null };
            if (application != null)
                foreach (string field in new[] { "VerifiedVersion", "LastAttemptVersion", "VerifiedAt", "FailureSince",
                    "NextAttemptAt", "Deferred", "Pending", "Checks", "Mismatches", "Repairs" })
                    receipt[field] = Read(application, field);
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash((byte[])Read(record, "Payload"))).Replace("-", "");
            return new { id, version = Read(record, "Version"), kind = Read(record, "Kind").ToString(),
                archetype = Read(record, "Archetype"), owner = Read(record, "Owner"), life = Read(record, "Life"),
                capturedAt = Read(record, "CapturedAt"), payloadSha256 = hash, application = receipt,
                viewNative = CwInstance(Read(view, "Native") as Object), appliedVersion = Read(view, "AppliedVersion") };
        }

        private static int? CwInstance(Object native) => native == null ? (int?)null : native.GetInstanceID();
        private static int CwReference(object value) => value == null ? 0 : RuntimeHelpers.GetHashCode(value);
        private static float[] CwMatrix(Matrix4x4 matrix) => Enumerable.Range(0, 16).Select(i => matrix[i]).ToArray();

        private object ConsistencyScores(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            var tracker = Read(_runner, "_scoreTracker") as ScoreTracker ?? throw new InvalidOperationException("ScoreTracker absent");
            if (op == "corrupt")
            {
                var before = ConsistencyScores(session, new JObject());
                var pilot = session.GetPlayer((ulong?)command["peer"] ?? session.LocalPeerId)
                    ?? throw new InvalidOperationException("Pilot missing");
                pilot.Kills += 17; pilot.Deaths += 19; pilot.Assists += 23;
                var teams = Read(tracker, "_teamKills") as IDictionary ?? throw new InvalidOperationException("Team score storage absent");
                var team = (TCAMultiplayer.Core.MultiplayerTeam)1;
                teams[team] = tracker.GetTeamKills(team) + 29;
                return new { before, after = ConsistencyScores(session, new JObject()),
                    boundary = "TEST native/presentation score corruption on client; canonical bytes/version not modified" };
            }
            if (op != "status") throw new ArgumentException("Unknown scores op");
            var record = CwRecords("Scores").SingleOrDefault();
            object canonical = CwDecode("WorldScoreState", record);
            var entries = Read(canonical, "Players") as IEnumerable;
            return new { record = CwRecord(record),
                canonical = canonical == null ? null : new { players = entries.Cast<object>().Select(p => new {
                    peer = Read(p, "Id"), kills = Read(p, "Kills"), deaths = Read(p, "Deaths"), assists = Read(p, "Assists") }).ToArray(),
                    teams = Read(canonical, "TeamKills") },
                actual = new { players = session.Players.Values.OrderBy(p => p.PeerId).Select(p => new {
                    peer = p.PeerId, kills = p.Kills, deaths = p.Deaths, assists = p.Assists }).ToArray(),
                    teams = Enumerable.Range(1, 4).Select(t => tracker.GetTeamKills((TCAMultiplayer.Core.MultiplayerTeam)t)).ToArray() } };
        }

        private object ConsistencyCraters(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            var native = WorldCraters2.Instance ?? throw new InvalidOperationException("Native crater manager absent");
            object pool = Read(native, "Craters") ?? throw new InvalidOperationException("Native crater pool absent");
            var matrices = (Matrix4x4[])Read(pool, "Matrices");
            var records = CwRecords("MapChange", "crater-slot");
            var pairs = records.Select(r => new { record = r, state = CwDecode("WorldMapState", r) }).ToArray();
            var occupied = new HashSet<int>(pairs.Select(p => (int)Read(p.state, "Slot")));
            if (op != "status")
            {
                var before = ConsistencyCraters(session, new JObject());
                int slot = (int?)command["slot"] ?? (occupied.Count > 0 ? occupied.Min() : -1);
                if (op == "origin")
                {
                    var origin = FloatingOrigin.Instance ?? throw new InvalidOperationException("Native floating origin absent");
                    // Full engine shift and its real callbacks; never edit only adapter offsets.
                    AccessTools.Method(typeof(FloatingOrigin), "OffsetAllObjects").Invoke(origin,
                        new object[] { new Vector3(64, 0, -32) });
                }
                else
                {
                    if (!occupied.Contains(slot)) throw new InvalidOperationException("Select a canonical live crater slot");
                    if (op == "matrix") { var value = matrices[slot]; value[0] += .75f; value[12] += 13; matrices[slot] = value; }
                    else if (op == "range") CwWrite(pool, "NumActiveMeshes", 0);
                    else if (op == "extra")
                    {
                        int extra = Enumerable.Range(0, matrices.Length).First(i => !occupied.Contains(i));
                        matrices[extra] = Matrix4x4.TRS(new Vector3(123, 0, 456), Quaternion.identity, Vector3.one * 7);
                        CwWrite(pool, "NumActiveMeshes", Math.Max((int)Read(pool, "NumActiveMeshes"), extra + 1));
                    }
                    else if (op == "pool")
                    {
                        // A genuine different native render pool, preserving its native assets.
                        var replacement = new InstancedMeshPool((Mesh)Read(pool, "Mesh"), (Material)Read(pool, "Material"), (uint)matrices.Length);
                        CwWrite(native, "Craters", replacement);
                    }
                    else throw new ArgumentException("Unknown crater op");
                }
                return new { before, after = ConsistencyCraters(session, new JObject()),
                    boundary = op == "origin" ? "Valid native full origin shift control" : "TEST client native crater corruption; canonical state unchanged" };
            }
            var service = (FloatingOriginService)Read(_runner, "_originService");
            service.GetCumulativeOffset(out double ox, out double oy, out double oz);
            return new { native = CwInstance(native), pool = CwReference(pool), matrices = CwReference(matrices),
                capacity = matrices.Length, active = Read(pool, "NumActiveMeshes"), next = Read(pool, "NextMeshIndex"),
                offset = new[] { ox, oy, oz },
                slots = pairs.Select(p => {
                    int slot = (int)Read(p.state, "Slot"); var expected = new Matrix4x4();
                    var source = (float[])Read(p.state, "Matrix"); for (int i = 0; i < 16; i++) expected[i] = source[i];
                    double x = (double)Read(p.state, "X"), y = (double)Read(p.state, "Y"), z = (double)Read(p.state, "Z");
                    Vector3 position = service.AbsoluteToLocal(x, y, z);
                    expected.SetColumn(3, new Vector4(position.x, position.y, position.z, 1));
                    service.LocalToAbsolute(matrices[slot].GetColumn(3), out double ax, out double ay, out double az);
                    return new { slot, record = CwRecord(p.record), expected = CwMatrix(expected), actual = CwMatrix(matrices[slot]),
                        absoluteExpected = new[] { x, y, z }, absoluteActual = new[] { ax, ay, az } };
                }).ToArray(),
                extras = Enumerable.Range(0, matrices.Length).Where(i => !occupied.Contains(i) && CwMatrix(matrices[i]).Any(v => v != 0))
                    .Select(i => new { slot = i, matrix = CwMatrix(matrices[i]) }).ToArray() };
        }

        private object ConsistencyBuildings(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status", key = (string)command["key"];
            var bodies = Read(Read(_runner, "_world"), "_mapBodies") as IDictionary
                ?? throw new InvalidOperationException("Native map registry absent");
            if (op != "status" && op != "candidates" && op != "inventory")
            {
                if (key == null || !bodies.Contains(key)) throw new InvalidOperationException("Exact native building key required");
                var before = ConsistencyBuildings(session, new JObject { ["key"] = key });
                var body = bodies[key]; var damage = Read(body, "Native") as Damageable;
                if (op == "restore_visual")
                {
                    if (_consistencyVisualKey != key || _consistencyVisualSession != session.SessionId
                        || _consistencyVisualMatch != session.MatchId || _consistencyVisualOwner == null
                        || _consistencyHeldVisual == null || Read(_consistencyVisualOwner, "visualModel") as GameObject != null)
                        throw new InvalidOperationException("No exact retained visual dependency to restore");
                    CwWrite(_consistencyVisualOwner, "visualModel", _consistencyHeldVisual);
                    _consistencyVisualKey = null; _consistencyVisualOwner = null; _consistencyHeldVisual = null;
                }
                else if (op == "replace_component")
                {
                    var saved = _consistencyBuildingReplacement;
                    if (saved == null || saved.Key != key || saved.Session != session.SessionId || saved.Match != session.MatchId
                        || saved.Owner == null || saved.Original != null || saved.Owner.GetComponents<Damageable>().Length != 0)
                        throw new InvalidOperationException("No completed owned component deletion in this exact match");
                    var replacement = saved.Owner.AddComponent<Damageable>();
                    foreach (var entry in saved.Fields) entry.Key.SetValue(replacement, entry.Value);
                    if (saved.Building != null) CwWrite(saved.Building, "damage", replacement);
                    _consistencyBuildingReplacement = null;
                    // No RegisterMapObject, ApplyMapState or receipt write. Production must discover the new component.
                }
                else
                {
                    if (damage == null) throw new InvalidOperationException("Native building damage component absent");
                    var building = damage.GetComponentInParent<Building>();
                    var target = building != null ? Read(building, "target") as Target : damage.GetComponentInParent<Target>();
                    if (op == "hp") damage.HitPoints = damage.HitPoints > 2 ? damage.HitPoints - 2 : damage.HitPoints + 2;
                    else if (op == "flags")
                    {
                        if (building == null || target == null) throw new InvalidOperationException("Requires real Building and Target facets");
                        CwWrite(building, "IsDestroyed", !building.IsDestroyed); target.IsDestroyed = !target.IsDestroyed;
                    }
                    else if (op == "withhold_visual")
                    {
                        var visual = building != null ? Read(building, "visualModel") as GameObject : null;
                        if (visual == null || _consistencyVisualKey != null)
                            throw new InvalidOperationException("Requires an original visual model and no outstanding dependency");
                        _consistencyVisualOwner = building; _consistencyHeldVisual = visual; _consistencyVisualKey = key;
                        _consistencyVisualSession = session.SessionId; _consistencyVisualMatch = session.MatchId;
                        CwWrite(building, "visualModel", null);
                    }
                    else if (op == "delete_component")
                    {
                        if (_consistencyBuildingReplacement != null || damage.GetType() != typeof(Damageable)
                            || damage.GetComponents<Damageable>().Length != 1 || damage.IsDestroyed)
                            throw new InvalidOperationException("Requires one living plain native Damageable and no outstanding replacement");
                        _consistencyBuildingReplacement = new ConsistencyBuildingReplacement {
                            Session = session.SessionId, Match = session.MatchId, Key = key, Owner = damage.gameObject,
                            Building = building, Original = damage,
                            Fields = typeof(Damageable).GetFields(Members | BindingFlags.DeclaredOnly).Where(f => !f.IsStatic)
                                .ToDictionary(f => f, f => f.GetValue(damage)) };
                        Object.Destroy(damage); // Deferred Unity destruction, observed on subsequent readback.
                    }
                    else throw new ArgumentException("Unknown building op");
                }
                return new { before, after = ConsistencyBuildings(session, new JObject { ["key"] = key }),
                    boundary = op == "replace_component" ? "TEST supplied native component replacement, NOT automatic building reconstruction"
                        : "TEST client native corruption; no host outcome or canonical record writes" };
            }
            var records = CwRecords("MapChange", "map-damage").Select(r => new { record = r, state = CwDecode("WorldMapState", r) })
                .ToDictionary(p => (string)Read(p.state, "Key"));
            var rows = new List<object>();
            foreach (DictionaryEntry entry in bodies)
            {
                string identity = (string)entry.Key;
                if (key != null && key != identity) continue;
                var damage = Read(entry.Value, "Native") as Damageable;
                var building = damage != null ? damage.GetComponentInParent<Building>() : Read(entry.Value, "Building") as Building;
                // Baseline map entries have no stored Root/Building/Target. Retain no fake success receipt.
                var target = building != null ? Read(building, "target") as Target : damage != null ? damage.GetComponentInParent<Target>() : Read(entry.Value, "Target") as Target;
                var root = damage != null ? damage.transform.root : Read(entry.Value, "Root") as Transform;
                var visual = building != null ? Read(building, "visualModel") as GameObject : null;
                var ruin = building != null ? Read(building, "destroyedModel") as GameObject : null;
                var loader = damage != null ? damage.GetComponentInParent<PrefabDistanceLoader>() : Read(entry.Value, "Loader") as PrefabDistanceLoader;
                double x = 0, y = 0, z = 0;
                if (root != null) ((FloatingOriginService)Read(_runner, "_originService")).LocalToAbsolute(root.position, out x, out y, out z);
                records.TryGetValue(identity, out var canonical);
                rows.Add(new { key = identity, record = CwRecord(canonical?.record),
                    canonical = canonical == null ? null : new { hp = Read(canonical.state, "Hp"), maxHp = Read(canonical.state, "MaxHp"), destroyed = Read(canonical.state, "Destroyed") },
                    native = CwInstance(damage), root = CwInstance(root), path = root == null ? null : PathOf(root),
                    absolutePosition = root == null ? null : new[] { x, y, z },
                    childPath = damage == null ? null : PathOf(damage.transform),
                    hp = damage == null ? (int?)null : damage.HitPoints, maxHp = damage == null ? (int?)null : damage.MaxHitpoints,
                    damageDestroyed = damage == null ? (bool?)null : damage.IsDestroyed,
                    building = CwInstance(building), buildingDestroyed = building == null ? (bool?)null : building.IsDestroyed,
                    target = CwInstance(target), targetDestroyed = target == null ? (bool?)null : target.IsDestroyed,
                    visual = CwInstance(visual), visualActive = visual == null ? (bool?)null : visual.activeSelf,
                    ruin = CwInstance(ruin), ruinActive = ruin == null ? (bool?)null : ruin.activeSelf,
                    loader = CwInstance(loader), loaderLoaded = loader == null ? null : Read(loader, "isLoaded"),
                    visualDependencyHeld = _consistencyVisualKey == identity,
                    replacementHeld = _consistencyBuildingReplacement?.Key == identity });
            }
            if (op == "inventory") return new { bodies = rows.ToArray(),
                canonicalWithoutBody = records.Where(pair => !bodies.Contains(pair.Key)).Select(pair => new {
                    key = pair.Key, record = CwRecord(pair.Value.record) }).ToArray() };
            return rows.ToArray();
        }
    }
}
