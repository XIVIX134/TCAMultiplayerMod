using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Falcon.Buildings;
using Falcon.Damage;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using Falcon.World;
using HarmonyLib;
using TCAMultiplayer.Patches;
using TCAMultiplayer.Protocol;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private sealed class MapBody
        {
            internal Damageable Native;
            internal WorldMapState State;
            internal ulong Id;
            internal int LastHp;
            internal bool LastDestroyed;
            internal Transform Root;
            internal int[] ChildIndices;
            internal string[] ChildNames;
            internal int ComponentIndex;
            internal Building Building;
            internal Target Target;
            internal bool HadBuilding, HadTarget;
            internal bool HadVisualModel, HadDestroyedModel;
            internal PrefabDistanceLoader Loader;
        }
        private readonly Dictionary<string, MapBody> _mapBodies = new Dictionary<string, MapBody>();
        private readonly Dictionary<Damageable, MapBody> _mapByNative = new Dictionary<Damageable, MapBody>();
        private readonly Dictionary<Transform, Vector3> _mapRootAnchors = new Dictionary<Transform, Vector3>();
        private readonly Dictionary<Damageable, string> _mapIdentities = new Dictionary<Damageable, string>();
        private readonly Dictionary<int, ulong> _craterSlots = new Dictionary<int, ulong>();
        private bool _mapIndexed;
        private bool _mapIndexFailed;
        private float _nextMapCapture;
        private int _craterAuditCursor;
        private InstancedMeshPool _observedCraterPool;
        private Matrix4x4[] _observedCraterMatrices;
        private static readonly AccessTools.FieldRef<WorldCraters2, InstancedMeshPool> CraterPool = AccessTools.FieldRefAccess<WorldCraters2, InstancedMeshPool>("Craters");
        private static readonly AccessTools.FieldRef<InstancedMeshPool, Matrix4x4[]> CraterMatrices = AccessTools.FieldRefAccess<InstancedMeshPool, Matrix4x4[]>("Matrices");
        private static readonly AccessTools.FieldRef<InstancedMeshPool, int> NextCrater = AccessTools.FieldRefAccess<InstancedMeshPool, int>("NextMeshIndex");
        private static readonly AccessTools.FieldRef<InstancedMeshPool, int> ActiveCraters = AccessTools.FieldRefAccess<InstancedMeshPool, int>("NumActiveMeshes");
        private static readonly AccessTools.FieldRef<PrefabDistanceLoader, bool> LoaderIsLoaded = AccessTools.FieldRefAccess<PrefabDistanceLoader, bool>("isLoaded");
        private static readonly AccessTools.FieldRef<Building, Damageable> BuildingDamage = AccessTools.FieldRefAccess<Building, Damageable>("damage");
        private static readonly AccessTools.FieldRef<Building, Target> BuildingTarget = AccessTools.FieldRefAccess<Building, Target>("target");
        private static readonly AccessTools.FieldRef<Building, GameObject> BuildingVisual = AccessTools.FieldRefAccess<Building, GameObject>("visualModel");
        private static readonly AccessTools.FieldRef<Building, GameObject> BuildingRuin = AccessTools.FieldRefAccess<Building, GameObject>("destroyedModel");

        private void InitializeMap()
        {
            Damageable.OnAnythingDestroyed += OnMapDestroyed;
            TargetManagement.OnTargetAdded += OnMapTargetAdded;
            WorldCombatPatch.BeforeCrater = BeforeCrater;
            WorldCombatPatch.AfterCrater = CaptureCrater;
            WorldCombatPatch.CratersCleared = ClearHostCraters;
        }

        private void ResetMap()
        {
            _mapIndexed = false; _mapIndexFailed = false; _mapBodies.Clear(); _mapByNative.Clear(); _craterSlots.Clear();
            _mapRootAnchors.Clear(); _mapIdentities.Clear();
            _nextMapCapture = 0; _craterAuditCursor = 0; _observedCraterPool = null; _observedCraterMatrices = null;
        }

        // Called after the serialized map load has completed and before loading
        // FlightGame. Root positions still contain their exact asset placement;
        // recovering them from shifted floats is not an identity operation.
        internal void CaptureMapIdentityAnchors(string sceneName)
        {
            if (!Active || _session.StateMachine.CurrentState != Core.GameState.Loading)
                throw new InvalidOperationException("Map identities require the current loading scope");
            var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByName(sceneName);
            if (!scene.IsValid() || !scene.isLoaded) throw new InvalidOperationException("Map identity scene is not loaded");
            foreach (var root in scene.GetRootGameObjects())
            {
                _mapRootAnchors[root.transform] = root.transform.position;
                foreach (var damage in root.GetComponentsInChildren<Damageable>(true))
                    _mapIdentities[damage] = MapIdentity(scene.name, root.name, root.transform.position,
                        PartKey(root.transform, damage.transform), Array.IndexOf(damage.GetComponents<Damageable>(), damage));
            }
        }

        internal static string MapIdentity(string scene, string root, Vector3 anchor, string part, int component)
        {
            string placement = anchor.x.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + ","
                + anchor.y.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + ","
                + anchor.z.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            string path = scene + "/" + root + "@" + placement + "/" + part + "#" + component;
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(path))).Replace("-", "");
        }

        private void DisposeMap()
        {
            Damageable.OnAnythingDestroyed -= OnMapDestroyed;
            TargetManagement.OnTargetAdded -= OnMapTargetAdded;
            WorldCombatPatch.BeforeCrater = null; WorldCombatPatch.AfterCrater = null; WorldCombatPatch.CratersCleared = null;
        }

        private MapBody RegisterMapObject(Damageable damage)
        {
            if (damage == null || damage.GetComponentInParent<UniAircraft>() != null || damage.GetComponentInParent<JVehicle2>() != null
                || damage.GetComponentInParent<Store>() != null || damage.GetComponentInParent<WingDamage>() != null
                || (damage.GetComponentInParent<Rigidbody>() != null && damage.GetComponentInParent<Building>() == null)
                || (damage.GetComponentInParent<Building>() == null && damage.GetComponentInParent<Target>() == null)) return null;
            if (_mapByNative.TryGetValue(damage, out var existing)) return existing;
            var root = damage.transform.root;
            // Native building placement can create many unparented roots named WaterTower
            // whose sibling index is zero. Their canonical map position identifies the placement.
            if (!_mapIdentities.TryGetValue(damage, out string key))
            {
                if (!_mapRootAnchors.TryGetValue(root, out var anchor))
                    throw new InvalidOperationException("Map root has no pre-flight placement identity: " + root.name);
                key = MapIdentity(damage.gameObject.scene.name, root.name, anchor,
                    PartKey(root, damage.transform), Array.IndexOf(damage.GetComponents<Damageable>(), damage));
                _mapIdentities[damage] = key;
            }
            var body = new MapBody { Native = damage, LastHp = damage.MaxHitpoints,
                State = new WorldMapState { Kind = 1, Key = key, Hp = damage.HitPoints, MaxHp = damage.MaxHitpoints, Destroyed = damage.IsDestroyed } };
            if (_mapBodies.TryGetValue(key, out var previous))
            {
                if (previous.Native != null) throw new InvalidOperationException("Duplicate map identity: " + key + " root=" + root.name);
                if (previous.State.MaxHp != damage.MaxHitpoints) return null;
                if (!ReferenceEquals(previous.Native, null)) _mapByNative.Remove(previous.Native);
                previous.Native = damage;
                BindMapComponents(previous, root);
                _mapByNative[damage] = previous;
                RestoreCanonicalHostMapBody(previous);
                return previous;
            }
            BindMapComponents(body, root);
            _mapBodies[key] = body; _mapByNative[damage] = body;
            return body;
        }

        private void OnMapTargetAdded(Target target)
        {
            if (!Active || !_mapIndexed || _mapIndexFailed || target == null) return;
            if (target.GetComponentInParent<UniAircraft>() != null || target.GetComponentInParent<JVehicle2>() != null) return;
            var root = target.transform.root;
            if (root == null || !_mapRootAnchors.ContainsKey(root)) return;
            // Native registry events cover newly loaded/replaced map structures and
            // buildings regardless of TargetType; pre-flight root anchoring filters
            // out unrelated dynamic entities without a per-view scene scan.
            try
            {
                var building = target.GetComponentInParent<Building>();
                foreach (var damage in (building != null ? building.GetComponentsInChildren<Damageable>(true)
                    : target.GetComponentsInChildren<Damageable>(true))) RegisterMapObject(damage);
            }
            catch (Exception ex) { FailMapIdentity(ex); }
        }

        private static void BindMapComponents(MapBody body, Transform root)
        {
            body.Root = root;
            var indices = new List<int>(); var names = new List<string>();
            for (var part = body.Native.transform; part != root && part != null; part = part.parent)
            { indices.Add(part.GetSiblingIndex()); names.Add(part.name); }
            indices.Reverse(); names.Reverse();
            body.ChildIndices = indices.ToArray(); body.ChildNames = names.ToArray();
            body.ComponentIndex = Array.IndexOf(body.Native.GetComponents<Damageable>(), body.Native);
            body.Building = body.Native.GetComponentInParent<Building>();
            if (body.Building != null && BuildingDamage(body.Building) != body.Native) body.Building = null;
            body.Target = body.Building != null ? BuildingTarget(body.Building) : body.Native.GetComponentInParent<Target>();
            body.HadBuilding |= body.Building != null; body.HadTarget |= body.Target != null;
            if (body.Building != null)
            {
                body.HadVisualModel |= BuildingVisual(body.Building) != null;
                body.HadDestroyedModel |= BuildingRuin(body.Building) != null;
            }
            body.Loader = body.Native.GetComponentInParent<PrefabDistanceLoader>();
        }

        private bool TryRebindMapBody(MapBody body)
        {
            if (body.Native != null) return true;
            if (body.Root == null) return false;
            var part = body.Root;
            for (int i = 0; i < body.ChildIndices.Length; i++)
            {
                int index = body.ChildIndices[i];
                if (index >= part.childCount) return false;
                part = part.GetChild(index);
                if (part.name != body.ChildNames[i]) return false;
            }
            var components = part.GetComponents<Damageable>();
            if (body.ComponentIndex >= components.Length) return false;
            var candidate = components[body.ComponentIndex];
            if (candidate == null || candidate.MaxHitpoints != body.State.MaxHp) return false;
            if (_mapByNative.TryGetValue(candidate, out var owner) && !ReferenceEquals(owner, body)) return false;
            if (!ReferenceEquals(body.Native, null)) _mapByNative.Remove(body.Native);
            body.Native = candidate; _mapByNative[candidate] = body;
            BindMapComponents(body, body.Root);
            RestoreCanonicalHostMapBody(body);
            return true;
        }

        // When a PrefabDistanceLoader unloads and later re-instantiates a map building
        // on the host, the fresh prefab starts at full health. Re-apply the host's
        // canonical damaged/destroyed state onto it before PublishMapDamage reads it
        // so distance reloading never resurrects destroyed buildings.
        private void RestoreCanonicalHostMapBody(MapBody body)
        {
            if (!_session.IsHost || body == null || body.Native == null) return;
            if (!body.LastDestroyed && body.LastHp == body.State.MaxHp) return;
            if (MapBodyMatches(body, body.State)) return;
            ApplyMapStateToNative(body, body.State);
        }

        private void UpdateMap()
        {
            if (_mapIndexFailed) return;
            if (!_mapIndexed)
            {
                try
                {
                    foreach (var damage in UnityEngine.Object.FindObjectsByType<Damageable>(FindObjectsSortMode.None)) RegisterMapObject(damage);
                    _mapIndexed = true;
                }
                catch (Exception ex)
                {
                    FailMapIdentity(ex);
                    return;
                }
            }
            if (!_session.IsHost) AuditExtraCraterSlots();
            if (!_session.IsHost || Time.unscaledTime < _nextMapCapture) return;
            _nextMapCapture = Time.unscaledTime + .5f;
            foreach (var body in _mapBodies.Values) PublishMapDamage(body);
        }

        private void OnMapDestroyed(DestroyedEvent destroyed)
        {
            if (!Active || !_session.IsHost || _mapIndexFailed || DamagePatch.NetworkDamageDepth > 0) return;
            try
            {
                var body = RegisterMapObject(destroyed.Destroyed);
                if (body != null) PublishMapDamage(body);
            }
            catch (Exception ex) { FailMapIdentity(ex); }
        }

        private void FailMapIdentity(Exception error)
        {
            if (_mapIndexFailed) return;
            _mapIndexFailed = true;
            string reason = "Cannot identify the loaded map objects: " + error.Message;
            try { Fault?.Invoke(reason); }
            catch (Exception callbackError) { Core.Log.Error("WORLD", reason + "; fault notification failed: " + callbackError); }
        }

        private void PublishMapDamage(MapBody body)
        {
            // Distance loaders intentionally destroy their child object. Native
            // absence is not authority for a kill; retain the last observation.
            if (!TryRebindMapBody(body)) return;
            int hp = body.Native.HitPoints;
            bool dead = body.Native.IsDestroyed;
            if (body.Id != 0 && hp == body.LastHp && dead == body.LastDestroyed) return;
            body.State.Hp = hp; body.State.Destroyed = dead;
            body.LastHp = hp; body.LastDestroyed = dead;
            if (body.Id == 0) body.Id = World.Create(WorldObjectKind.MapChange, _session.LocalPeerId, 0, "map-damage", body.State.Serialize()).Id;
            else World.Update(body.Id, body.State.Serialize());
        }

        private int BeforeCrater(WorldCraters2 native)
        {
            if (!Active) return -1;
            if (!_session.IsHost) return -2;
            return NextCrater(CraterPool(native));
        }

        private void CaptureCrater(WorldCraters2 native, int slot)
        {
            if (!Active || !_session.IsHost || slot < 0) return;
            var matrix = CraterMatrices(CraterPool(native))[slot];
            var state = new WorldMapState { Kind = 2, Slot = slot, Matrix = new float[16] };
            _origin.LocalToAbsolute(matrix.GetColumn(3), out state.X, out state.Y, out state.Z);
            for (int i = 0; i < 16; i++) state.Matrix[i] = matrix[i];
            // A world ID represents the native pool slot. Reuse updates its version rather
            // than accumulating more than the game's 1023 visible craters.
            if (_craterSlots.TryGetValue(slot, out ulong id)) World.Update(id, state.Serialize());
            else _craterSlots[slot] = World.Create(WorldObjectKind.MapChange, _session.LocalPeerId, 0, "crater-slot", state.Serialize()).Id;
        }

        private void ClearHostCraters(WorldCraters2 native)
        {
            if (!Active) return;
            if (!_session.IsHost)
            {
                foreach (var view in _views.Values)
                    if (view.Record.Kind == WorldObjectKind.MapChange && view.Record.Archetype == "crater-slot") view.AppliedVersion = 0;
                return;
            }
            foreach (ulong id in _craterSlots.Values.ToArray()) World.Remove(Scope, id);
            _craterSlots.Clear();
        }

        private bool ApplyMapState(View view)
        {
            var state = WorldMapState.Deserialize(view.Record.Payload);
            if (state == null) return false;
            if (state.Kind == 2)
            {
                _craterSlots[state.Slot] = view.Record.Id;
                var native = WorldCraters2.Instance;
                if (native == null) return false;
                var pool = CraterPool(native);
                if (pool == null) return false;
                var matrices = CraterMatrices(pool);
                if (matrices == null || state.Slot >= matrices.Length) return false;
                var matrix = new Matrix4x4();
                for (int i = 0; i < 16; i++) matrix[i] = state.Matrix[i];
                var position = _origin.AbsoluteToLocal(state.X, state.Y, state.Z);
                matrix.SetColumn(3, new Vector4(position.x, position.y, position.z, 1));
                if (!CraterMatrixMatches(matrices[state.Slot], matrix) || ActiveCraters(pool) <= state.Slot
                    || ActiveCraters(pool) > matrices.Length)
                {
                    MarkNativeMismatch(view);
                    matrices[state.Slot] = matrix;
                    ActiveCraters(pool) = Math.Min(matrices.Length, Math.Max(ActiveCraters(pool), state.Slot + 1));
                }
                view.Native = native;
                if (!ReferenceEquals(CraterPool(native), pool) || !ReferenceEquals(CraterMatrices(pool), matrices)
                    || !CraterMatrixMatches(matrices[state.Slot], matrix) || ActiveCraters(pool) <= state.Slot
                    || ActiveCraters(pool) > matrices.Length) return false;
            }
            else
            {
                if (!_mapIndexed) return false;
                if (!_mapBodies.TryGetValue(state.Key, out var body))
                {
                    // Distance-loaded structures exist only near each peer's camera, and the
                    // host publishes those near its own. Unloaded content here already matches
                    // a pristine record; damage waits until the object loads and registers.
                    if (!state.Destroyed && state.Hp == state.MaxHp) return true;
                    return DeferNativeApplication(view);
                }
                if (!TryRebindMapBody(body))
                {
                    view.Native = null;
                    if (state.Destroyed)
                    {
                        // Deleting just the damage component does not delete a
                        // surviving building/target. Verify those facets too.
                        if (body.Building != null && BuildingTarget(body.Building) != body.Target) return false;
                        bool terminalMatches = (body.Building == null || body.Building.IsDestroyed)
                            && (body.Target == null || body.Target.IsDestroyed);
                        if (!terminalMatches)
                        {
                            MarkNativeMismatch(view);
                            if (body.Building != null && !body.Building.IsDestroyed) body.Building.DestroyBuilding();
                            if (body.Target != null) body.Target.IsDestroyed = true;
                        }
                        return (body.Building == null || body.Building.IsDestroyed)
                            && (body.Target == null || body.Target.IsDestroyed);
                    }
                    // A proven unloaded distance-loader child is an expected
                    // dependency. An absent required body with no safe factory
                    // is a diagnosable failure, never an applied healthy record.
                    if (body.Loader != null && !LoaderIsLoaded(body.Loader)) return DeferNativeApplication(view);
                    MarkNativeMismatch(view);
                    return false;
                }
                if (body.Native.MaxHitpoints != state.MaxHp) throw new InvalidOperationException("Map object definition differs from the host");
                if (MapBodyMatches(body, state)) { view.Native = body.Native; return true; }
                MarkNativeMismatch(view);
                if ((body.HadBuilding && body.Building == null) || (body.HadTarget && body.Target == null)) return false;
                if (body.Building != null && (BuildingDamage(body.Building) != body.Native
                    || BuildingTarget(body.Building) != body.Target)) return false;
                ApplyMapStateToNative(body, state);
                view.Native = body.Native;
                if (!MapBodyMatches(body, state)) return false;
            }
            view.AppliedVersion = view.Record.Version;
            return true;
        }

        private static void ApplyMapStateToNative(MapBody body, WorldMapState state)
        {
            if (!state.Destroyed)
            {
                if (body.Building != null && (body.Native.IsDestroyed || body.Building.IsDestroyed
                    || (body.Target != null && body.Target.IsDestroyed)
                    || !BuildingPresentationMatches(body.Building, false, body.HadVisualModel, body.HadDestroyedModel)))
                    body.Building.RepairBuilding();
                else if (body.Native.IsDestroyed) body.Native.Revive();
                if (body.Target != null) body.Target.IsDestroyed = false;
            }
            if (state.Destroyed && !body.Native.IsDestroyed)
            {
                var damage = body.Native; bool invincible = damage.IsInvincible; float multiplier = damage.DifficultyMultiplier;
                DamagePatch.NetworkDamageDepth++; damage.IsInvincible = false; damage.DifficultyMultiplier = 1;
                try { damage.ApplyDebugDamage(Math.Max(1, damage.HitPoints + 1)); }
                finally
                {
                    DamagePatch.NetworkDamageDepth--;
                    if (damage != null) { damage.IsInvincible = invincible; damage.DifficultyMultiplier = multiplier; }
                }
            }
            if (state.Destroyed && body.Building != null && !body.Building.IsDestroyed) body.Building.DestroyBuilding();
            if (state.Destroyed && body.Target != null) body.Target.IsDestroyed = true;
            if (body.Native != null) body.Native.HitPoints = state.Hp;
        }

        private static bool MapBodyMatches(MapBody body, WorldMapState state)
        {
            if (body.Native == null) return state.Destroyed;
            if (body.Native.HitPoints != state.Hp || body.Native.MaxHitpoints != state.MaxHp
                || body.Native.IsDestroyed != state.Destroyed) return false;
            if ((body.HadBuilding && body.Building == null) || (body.HadTarget && body.Target == null)) return false;
            if (body.Building != null && (BuildingDamage(body.Building) != body.Native
                || BuildingTarget(body.Building) != body.Target || body.Building.IsDestroyed != state.Destroyed
                || !BuildingPresentationMatches(body.Building, state.Destroyed, body.HadVisualModel, body.HadDestroyedModel))) return false;
            return body.Target == null || body.Target.IsDestroyed == state.Destroyed;
        }

        private static bool BuildingPresentationMatches(Building building, bool destroyed, bool hadVisual, bool hadRuin)
        {
            var visual = BuildingVisual(building); var ruin = BuildingRuin(building);
            // HasDestroyedModel is computed from the current live references.
            // Losing a required model must not redefine the original structure
            // as content which never had models, or falsely finish catch-up.
            if ((hadVisual && visual == null) || (hadRuin && ruin == null)) return false;
            // Animated destruction owns its moving transforms and model switch.
            if (destroyed) return true;
            return (visual == null || visual.activeSelf) && (ruin == null || !ruin.activeSelf);
        }

        private static bool CraterMatrixMatches(Matrix4x4 actual, Matrix4x4 expected)
        {
            for (int i = 0; i < 16; i++)
            {
                float tolerance = i == 12 || i == 13 || i == 14 ? .025f : .0001f;
                if (float.IsNaN(actual[i]) || float.IsInfinity(actual[i]) || Math.Abs(actual[i] - expected[i]) > tolerance) return false;
            }
            return true;
        }

        private void AuditExtraCraterSlots()
        {
            var native = WorldCraters2.Instance;
            if (native == null) return;
            var pool = CraterPool(native);
            if (pool == null) return;
            var matrices = CraterMatrices(pool);
            if (matrices == null || matrices.Length == 0) return;
            if (!ReferenceEquals(pool, _observedCraterPool) || !ReferenceEquals(matrices, _observedCraterMatrices))
            { _observedCraterPool = pool; _observedCraterMatrices = matrices; _craterAuditCursor = 0; }
            // Preserve valid holes/high-water ranges. A bounded sweep also
            // clears corruption in inactive slots before they become visible.
            ActiveCraters(pool) = Math.Max(0, Math.Min(matrices.Length, ActiveCraters(pool)));
            for (int i = 0; i < Math.Min(16, matrices.Length); i++)
            {
                int slot = _craterAuditCursor++ % matrices.Length;
                if (!_craterSlots.ContainsKey(slot)) matrices[slot] = new Matrix4x4();
            }
            _craterAuditCursor %= matrices.Length;
        }

        private void RemoveMapView(View view)
        {
            var state = WorldMapState.Deserialize(view.Record.Payload);
            if (state?.Kind != 2 || !_craterSlots.TryGetValue(state.Slot, out ulong owner) || owner != view.Record.Id) return;
            _craterSlots.Remove(state.Slot);
            var native = WorldCraters2.Instance;
            if (native == null) return;
            var pool = CraterPool(native);
            if (pool == null) return;
            var matrices = CraterMatrices(pool);
            if (matrices != null && state.Slot < matrices.Length) matrices[state.Slot] = new Matrix4x4();
        }
    }
}
