#if TRANSIENT_CONSISTENCY_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Falcon;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.Weapons;
using HarmonyLib;
using TCAMultiplayer.Protocol;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private sealed class View
        {
            internal WorldRecord Record;
            internal Component Native;
            internal uint AppliedVersion, LastEffect, PendingEffect;
            internal double EffectRetryUntil;
            internal bool ApplicationDeferred, NativeMismatch;
            internal NativeApplicationState Application = new NativeApplicationState();
            internal float FirstFailure = -1;
        }
        private readonly Core.GameSession _session = new Core.GameSession();
        private readonly FakeInputs _inputs = new FakeInputs();
        private readonly Game.FloatingOriginService _origin = new Game.FloatingOriginService();
        private readonly ReplicatedWorld World = new ReplicatedWorld(false, new WorldScope(11, 1));
        private WorldScope Scope => World.Scope;
        private readonly Dictionary<ulong, View> _views = new Dictionary<ulong, View>();
        private readonly Dictionary<ulong, Target> _targets = new Dictionary<ulong, Target>();
        private readonly Dictionary<ulong, MunitionBody> _munitions = new Dictionary<ulong, MunitionBody>();
        private readonly Dictionary<Component, MunitionBody> _munitionBodies = new Dictionary<Component, MunitionBody>();
        private readonly Dictionary<uint, MunitionBody> _predictedMunitions = new Dictionary<uint, MunitionBody>();
        private readonly Dictionary<Bullet2, BulletBody> _bulletOwners = new Dictionary<Bullet2, BulletBody>();
        private readonly Dictionary<ulong, BulletBody> _bullets = new Dictionary<ulong, BulletBody>();
        private readonly Dictionary<uint, BulletBody> _predictedBullets = new Dictionary<uint, BulletBody>();
        private readonly Dictionary<ulong, CountermeasureBody> _countermeasures = new Dictionary<ulong, CountermeasureBody>();
        private readonly Dictionary<uint, CountermeasureBody> _predictedCountermeasures = new Dictionary<uint, CountermeasureBody>();
        private readonly List<uint> _expiredPredictions = new List<uint>();
        private readonly List<ulong> _scratch = new List<ulong>();
        private readonly Dictionary<ulong, double> _retireAt = new Dictionary<ulong, double>();
        private readonly FakeStates _states = new FakeStates();
        private readonly FakeGunPresentation _gunPresentation = new FakeGunPresentation();
        private bool _materializingMunition, _materializingBullet, _bulletEffectFailureReported;
        private bool _disposed;
        private int NativeChecks, NativeMismatches, NativeRepairs;
        private static Action<Bullet2> _captureBulletAllocation;
        private static Action<Store> _captureMunitionAllocation;
        private float _nextCombatCapture;
        private static readonly AccessTools.FieldRef<Bomblet, StoreData> BombletData = AccessTools.FieldRefAccess<Bomblet, StoreData>("storeData");
        private static readonly AccessTools.FieldRef<Falcon.Targeting.Flare, Vector3> FlareVelocity = AccessTools.FieldRefAccess<Falcon.Targeting.Flare, Vector3>("velocity");
        private static readonly AccessTools.FieldRef<Falcon.Targeting.Flare, float> FlareAge = AccessTools.FieldRefAccess<Falcon.Targeting.Flare, float>("timeSinceLaunch");
        private static readonly AccessTools.FieldRef<Falcon.Targeting.Flare, bool> FlareFired = AccessTools.FieldRefAccess<Falcon.Targeting.Flare, bool>("isFired");
        private static readonly AccessTools.FieldRef<Chaff, Vector3> ChaffVelocity = AccessTools.FieldRefAccess<Chaff, Vector3>("velocity");
        private static readonly AccessTools.FieldRef<Chaff, float> ChaffAge = AccessTools.FieldRefAccess<Chaff, float>("timeSinceLaunch");
        private static readonly AccessTools.FieldRef<Chaff, bool> ChaffFired = AccessTools.FieldRefAccess<Chaff, bool>("isFired");
        private static readonly AccessTools.FieldRef<Bullet2Manager, bool> BulletManagerReady = AccessTools.FieldRefAccess<Bullet2Manager, bool>("IsInitialized");
        private static readonly AccessTools.FieldRef<Bullet2Manager, Dictionary<string, RingBuffer<ParticleSystem>>> BulletEffects = AccessTools.FieldRefAccess<Bullet2Manager, Dictionary<string, RingBuffer<ParticleSystem>>>("SpawnedEffects");
        private static readonly AccessTools.FieldRef<RingBuffer<ParticleSystem>, ParticleSystem[]> BulletEffectSlots = AccessTools.FieldRefAccess<RingBuffer<ParticleSystem>, ParticleSystem[]>("Data");
        private static readonly AccessTools.FieldRef<RingBuffer<ParticleSystem>, int> BulletEffectIndex = AccessTools.FieldRefAccess<RingBuffer<ParticleSystem>, int>("Index");
        private Target ResolveTarget(ulong id) => _targets.TryGetValue(id, out var target) && target != null ? target : null;
        private Gun2 ResolveSourceGun(WorldRecord record, int index) => new Gun2();
        private bool AmmoBeltPredictionMatches(Bullet2 bullet, string archetype) => bullet.Data?.Name == archetype;
        private void UpdateMap() { }
        private void CaptureDamage() { }
        private void CaptureCountermeasureMotion(CountermeasureBody body) { }
        private void CaptureChildMotion(MunitionBody body) { }
        private void UpdateSupportedGuidance(Munition body, ulong source) { }
        private WorldMotionState ReadMunitionPose(Munition body) => new WorldMotionState();
        private void EndMunition(MunitionBody body, Vector3 position, string effect) { }
        private void CaptureBulletMotion(BulletBody body) { }
        internal static void OnPoolAllocation(Bullet2 bullet) => _captureBulletAllocation?.Invoke(bullet);
        internal static void OnStoreAllocation(Store store) => _captureMunitionAllocation?.Invoke(store);

        private static T Make<T>() where T : Component, new() => new GameObject().AddComponent<T>();
        private static void Assert(bool value, string detail) { if (!value) throw new Exception(detail); }
        private View MakeView(WorldObjectKind kind, WorldMotionState state = null, ulong id = 20, string archetype = null, ulong owner = 2)
        {
            state = state ?? new WorldMotionState { Lifetime = 20, Age = 1, Vx = 20 };
            var record = new WorldRecord(Scope, id, 1, kind, owner, 1, archetype ?? (kind == WorldObjectKind.Countermeasure ? "flare" : "test"), state.Serialize(), _inputs.HostTime);
            World.Accept(record); var view = new View { Record = record }; _views[id] = view; return view;
        }
        private void Change(View view, WorldMotionState state)
        {
            var r = view.Record;
            view.Record = new WorldRecord(r.Scope, r.Id, r.Version + 1, r.Kind, r.Owner, r.Life, r.Archetype, state.Serialize(), _inputs.HostTime);
            World.Accept(view.Record);
        }
        private bool Apply(View view) => ApplyAndVerify(view, _inputs.HostTime);
        // Only dispatch is narrowed here; adapter application, current-view checks,
        // verification receipts and mismatch helpers are extracted production code.
        private bool TryApply(View view)
        {
            return view.Record.Kind == WorldObjectKind.Bullet ? ApplyBullet(view)
                : view.Record.Kind == WorldObjectKind.Countermeasure ? ApplyCountermeasure(view) : ApplyMunition(view);
        }
        private static void Step(RemoteCampaignMissile controller) => typeof(RemoteCampaignMissile).GetMethod("FixedUpdate", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(controller, null);
        private static int Bodies => GameObject.All.Count(g => !g.Destroyed && !g.IsPrefab && g.GetComponents<Component>().Any(c => c is Munition || c is Bomblet || c is Flare || c is Chaff));
        private static void Reset()
        {
            GameObject.All.Clear(); Faults.Reset(); Time.fixedTime = Time.unscaledTime = 10;
            GameDataStores.Data = new StoreData { Name = "test" }; GameDataBullets.Data = new BulletData { Name = "test" };
            Bullet2Manager.Instance = Make<Bullet2Manager>();
            var effect = Make<ParticleSystem>(); effect.gameObject.IsPrefab = true;
            Bullet2Manager.Instance.SpawnedEffects["impact"] = new RingBuffer<ParticleSystem> { Data = new[] { effect } };
            GameData.EffectsAvailable = true; Resources.Available = true;
        }
        private static int Main()
        {
            int failed = 0, passed = 0;
            Action<string, Action<NativeWorldReplication>> run = (name, test) => {
                Reset(); var world = new NativeWorldReplication();
                try { test(world); passed++; Console.WriteLine("PASS " + name); }
                catch (Exception ex) { failed++; Console.WriteLine("FAIL " + name + ": " + ex.GetBaseException().Message); }
            };
            run("clock_unavailable_never_verifies", w => {
                w._inputs.HasClock = false;
                foreach (var kind in new[] { WorldObjectKind.Munition, WorldObjectKind.Bomblet, WorldObjectKind.Bullet, WorldObjectKind.Countermeasure }) {
                    var v = w.MakeView(kind, id: (ulong)(20 + (int)kind));
                    Assert(!w.Apply(v) && v.ApplicationDeferred && v.AppliedVersion == 0 && v.Native == null, kind.ToString());
                }
            });
            run("missing_source_defers_then_rebinds_same_version", w => {
                var v = w.MakeView(WorldObjectKind.Bullet, new WorldMotionState { Lifetime = 20, Source = 7 });
                Assert(!w.Apply(v) && v.ApplicationDeferred, "unresolved source verified");
                var bullet = (Bullet2)v.Native; var target = Make<Target>(); w._targets[7] = target;
                Assert(w.Apply(v) && ReferenceEquals(v.Native, bullet) && bullet.FiredFrom == target, "source did not rebind");
            });
            run("retired_source_does_not_bind_new_life", w => {
                w.World.Remove(w.Scope, 7); w._targets[8] = Make<Target>();
                var v = w.MakeView(WorldObjectKind.Bullet, new WorldMotionState { Lifetime = 20, Source = 7 });
                Assert(w.Apply(v) && ((Bullet2)v.Native).FiredFrom == null, "retired source blocked or redirected");
            });
            run("terminal_campaign_source_allows_airborne_weapon", w => {
                w.World.Accept(new WorldRecord(w.Scope, 7, 1, WorldObjectKind.Vehicle, 0, 0, "vehicle", WorldActorState.Encode(false, 0), 10));
                var v = w.MakeView(WorldObjectKind.Munition, new WorldMotionState { Lifetime = 20, Source = 7 });
                Assert(w.Apply(v) && ((Munition)v.Native).Ownship == null, "terminal source blocked airborne weapon");
            });
            run("missing_target_remains_pending_until_same_version_arrives", w => {
                var source = Make<Target>(); w._targets[7] = source;
                var v = w.MakeView(WorldObjectKind.Munition, new WorldMotionState { Lifetime = 20, Source = 7, Target = 8, Tracking = true });
                Assert(!w.Apply(v) && v.ApplicationDeferred && v.Application.Pending && !v.Application.IsVerified(1), "unresolved target verified");
                var missile = (Munition)v.Native; var controller = missile.GetComponent<RemoteCampaignMissile>();
                Assert(missile.Ownship == source && missile.Target == null && !missile.Seeker.IsTracking && Bodies == 1, "pending dependency duplicated or falsely tracked");
                Assert(!w.Apply(v) && ReferenceEquals(v.Native, missile) && missile.Launches == 1, "pending retry replaced or relaunched body");
                var target = Make<Target>(); w._targets[8] = target;
                Assert(w.Apply(v) && v.Application.IsVerified(1) && !v.Application.Pending && v.Record.Version == 1
                    && ReferenceEquals(v.Native, missile) && missile.Target == target && missile.Seeker.IsTracking
                    && ReferenceEquals(controller, missile.GetComponent<RemoteCampaignMissile>()) && missile.Launches == 1 && Bodies == 1,
                    "late dependency failed to repair original missile at unchanged version");
            });
            foreach (var kind in new[] { WorldObjectKind.Bullet, WorldObjectKind.Bomblet, WorldObjectKind.Munition }) {
                var selected = kind;
                run("source_deletion_pending_then_replacement_" + kind, w => {
                    w.World.Accept(new WorldRecord(w.Scope, 7, 1, WorldObjectKind.Aircraft, 2, 1, "plane", WorldActorState.Encode(true, 1), 10));
                    var source = Make<Target>(); w._targets[7] = source;
                    var v = w.MakeView(selected, new WorldMotionState { Lifetime = 20, Source = 7, Age = 2 });
                    Assert(w.Apply(v) && v.Application.IsVerified(1), "initial"); var native = v.Native;
                    Object.Destroy(source);
                    Assert(!w.Apply(v) && v.ApplicationDeferred && v.Application.Pending && !v.Application.IsVerified(1)
                        && v.Application.VerifiedVersion == 0 && v.AppliedVersion == 1 && ReferenceEquals(native, v.Native),
                        "previous receipt or allocation hid missing source");
                    w._inputs.HostTime += .05;
                    Assert(!v.Application.ShouldAttempt(1, w._inputs.HostTime), "pending dependency bypassed retry interval");
                    w._inputs.HostTime += .06;
                    Assert(v.Application.ShouldAttempt(1, w._inputs.HostTime), "pending dependency never becomes retryable");
                    var replacement = Make<Target>(); w._targets[7] = replacement;
                    Assert(w.Apply(v) && v.Application.IsVerified(1) && v.Record.Version == 1 && ReferenceEquals(native, v.Native), "replacement did not repair same-version body");
                    var rebound = native is Bullet2 bullet ? bullet.FiredFrom : native is Bomblet bomblet ? bomblet.OwnShip : ((Munition)native).Ownship;
                    Assert(rebound == replacement, "projectile kept obsolete source handle");
                    Assert(!(native is Munition missile) || missile.Launches == 1, "source replacement relaunched missile");
                });
            }
            run("live_source_replacement_rebinds_without_new_projectile", w => {
                var source = Make<Target>(); w._targets[7] = source;
                var v = w.MakeView(WorldObjectKind.Munition, new WorldMotionState { Lifetime = 20, Source = 7 });
                Assert(w.Apply(v), "initial"); var missile = (Munition)v.Native;
                var replacement = Make<Target>(); w._targets[7] = replacement;
                Assert(w.Apply(v) && ReferenceEquals(missile, v.Native) && missile.Ownship == replacement && source != null
                    && missile.Launches == 1 && v.Application.Mismatches == 1 && v.Application.Repairs == 1,
                    "live replacement was not detected and repaired against current registry");
            });
            run("target_deletion_then_replacement_preserves_motor_progress", w => {
                var target = Make<Target>(); w._targets[8] = target;
                var v = w.MakeView(WorldObjectKind.Munition, new WorldMotionState { Lifetime = 20, Age = 6, Target = 8, Tracking = true });
                Assert(w.Apply(v), "initial"); var missile = (Munition)v.Native; var motor = missile.Motors[0];
                float advanced = motor.Advanced; Object.Destroy(target);
                Assert(!w.Apply(v) && v.ApplicationDeferred && !v.Application.IsVerified(1)
                    && missile.Target == null && !missile.Seeker.IsTracking, "missing target kept stale seeker or verification");
                var replacement = Make<Target>(); w._targets[8] = replacement;
                Assert(w.Apply(v) && v.Application.IsVerified(1) && ReferenceEquals(v.Native, missile) && missile.Target == replacement
                    && missile.Seeker.IsTracking && missile.Launches == 1 && motor.Advanced == advanced,
                    "target recovery changed body, launch history, or motor progress");
            });
            run("retired_dependencies_ignore_cached_handles_and_new_life", w => {
                var oldSource = Make<Target>(); var oldTarget = Make<Target>(); w._targets[7] = oldSource; w._targets[8] = oldTarget;
                var v = w.MakeView(WorldObjectKind.Munition, new WorldMotionState { Lifetime = 20, Source = 7, Target = 8, Tracking = true });
                Assert(w.Apply(v), "initial"); var missile = (Munition)v.Native;
                w.World.Remove(w.Scope, 7); w.World.Remove(w.Scope, 8);
                w._targets[9] = Make<Target>(); w._targets[10] = Make<Target>();
                Assert(w.Apply(v) && v.Application.IsVerified(1) && ReferenceEquals(v.Native, missile)
                    && missile.Ownship == null && missile.Target == null && !missile.Seeker.IsTracking
                    && oldSource != null && oldTarget != null && missile.Launches == 1,
                    "retired identity bound stale handle or replacement life");
            });
            run("missing_bomblet_data_never_launches", w => {
                GameDataStores.Data = null; var v = w.MakeView(WorldObjectKind.Bomblet);
                Assert(!w.Apply(v) && Bodies == 0, "null-data bomblet accepted");
            });
            foreach (var kind in new[] { WorldObjectKind.Munition, WorldObjectKind.Bomblet, WorldObjectKind.Countermeasure }) {
                var selected = kind;
                run("failed_creation_cleans_" + kind, w => {
                    Faults.ThrowLaunch = true; var v = w.MakeView(selected);
                    for (int i = 0; i < 3; i++) { try { w.Apply(v); } catch (InvalidOperationException) { } }
                    Assert(Bodies == 0 && v.Native == null, "failed allocation escaped ownership: " + Bodies);
                    Faults.ThrowLaunch = false;
                    Assert(w.Apply(v) && Bodies == 1, "recovery did not produce exactly one body");
                });
            }
            run("countermeasure_same_version_lifetime_and_activity", w => {
                var v = w.MakeView(WorldObjectKind.Countermeasure); Assert(w.Apply(v), "initial");
                var flare = (Flare)v.Native; flare.TimeToLive = 999; flare.enabled = false; flare.gameObject.SetActive(false);
                Assert(w.Apply(v) && flare.TimeToLive == 20 && flare.enabled && flare.gameObject.activeInHierarchy, "drift retained");
            });
            run("countermeasure_wrong_type_rebuilds", w => {
                var v = w.MakeView(WorldObjectKind.Countermeasure); Assert(w.Apply(v), "initial"); Object.Destroy(v.Native.gameObject);
                var wrong = Make<Chaff>(); wrong.FireChaff(Vector3.zero); v.Native = wrong;
                w._countermeasures[v.Record.Id] = new CountermeasureBody { Id = v.Record.Id, Native = wrong };
                Assert(w.Apply(v) && v.Native is Flare && wrong == null, "wrong component accepted");
            });
            run("countermeasure_unfired_rebuilds", w => {
                var v = w.MakeView(WorldObjectKind.Countermeasure); Assert(w.Apply(v), "initial");
                var old = (Flare)v.Native; FlareFired(old) = false;
                Assert(w.Apply(v) && !ReferenceEquals(v.Native, old) && FlareFired((Flare)v.Native), "unfired body accepted");
            });
            run("predicted_countermeasure_adopts_canonical_lifetime", w => {
                var flare = Make<Flare>(); flare.FireFlare(Vector3.zero);
                var state = new WorldMotionState { Lifetime = 9, Request = 1, Epoch = 1 };
                var v = w.MakeView(WorldObjectKind.Countermeasure, state, owner: 1);
                w._predictedCountermeasures[1] = new CountermeasureBody { Native = flare, Life = 1, State = state };
                Assert(w.Apply(v) && ReferenceEquals(v.Native, flare) && flare.TimeToLive == 9, "prediction lifetime not canonical");
            });
            run("missing_prefab_defers_without_allocation", w => {
                Resources.Available = false;
                foreach (var kind in new[] { WorldObjectKind.Munition, WorldObjectKind.Bomblet, WorldObjectKind.Countermeasure }) {
                    var v = w.MakeView(kind, id: (ulong)(110 + (int)kind));
                    Assert(!w.Apply(v) && v.ApplicationDeferred && v.Native == null && Bodies == 0, "missing prefab not deferred");
                }
            });
            run("existing_bullet_requires_live_manager", w => {
                var v = w.MakeView(WorldObjectKind.Bullet); Assert(w.Apply(v), "initial");
                Bullet2Manager.Instance.IsInitialized = false;
                Assert(!w.Apply(v) && v.ApplicationDeferred, "unavailable simulation manager accepted");
                Bullet2Manager.Instance.IsInitialized = true; Assert(w.Apply(v), "manager recovery");
            });
            run("component_deletion_cleans_owned_root_before_recreation", w => {
                foreach (var kind in new[] { WorldObjectKind.Munition, WorldObjectKind.Bomblet, WorldObjectKind.Countermeasure, WorldObjectKind.Bullet }) {
                    var v = w.MakeView(kind, id: (ulong)(130 + (int)kind)); Assert(w.Apply(v), "initial");
                    var root = v.Native.gameObject; Object.Destroy(v.Native);
                    Assert(w.Apply(v) && v.Native != null && !ReferenceEquals(v.Native.gameObject, root)
                        && (root == null || !root.activeInHierarchy), "orphaned root after component deletion: " + kind);
                }
            });
            run("lost_view_handle_rebinds_owned_allocation", w => {
                foreach (var kind in new[] { WorldObjectKind.Munition, WorldObjectKind.Bomblet, WorldObjectKind.Countermeasure, WorldObjectKind.Bullet }) {
                    var v = w.MakeView(kind, id: (ulong)(150 + (int)kind)); Assert(w.Apply(v), "initial");
                    var native = v.Native; v.Native = null;
                    Assert(w.Apply(v) && ReferenceEquals(v.Native, native), "lost handle duplicated allocation: " + kind);
                }
            });
            run("missile_controller_and_safety_same_version", w => {
                var v = w.MakeView(WorldObjectKind.Munition); Assert(w.Apply(v), "initial"); var m = (Munition)v.Native;
                var controller = m.GetComponent<RemoteCampaignMissile>(); controller.enabled = false; m.enabled = true;
                var collider = m.gameObject.AddComponent<Collider>(); collider.enabled = true;
                Assert(w.Apply(v) && controller.enabled && !m.enabled && !collider.enabled, "unsafe state accepted");
            });
            run("missile_controller_reattach_does_not_double_motor", w => {
                var v = w.MakeView(WorldObjectKind.Munition, new WorldMotionState { Lifetime = 20, Age = 6 }); Assert(w.Apply(v), "initial");
                var m = (Munition)v.Native; var controller = m.GetComponent<RemoteCampaignMissile>(); Step(controller);
                Assert(Math.Abs(m.Motors[0].Advanced - 6) < .001, "fresh catch-up did not advance to six");
                Object.Destroy(controller); Assert(w.Apply(v), "reattach"); Step(m.GetComponent<RemoteCampaignMissile>());
                Assert(Math.Abs(m.Motors[0].Advanced - 6) < .001 && m.Launches == 1, "motor advanced twice: " + m.Motors[0].Advanced);
            });
            run("explicit_controller_reattach_preserves_native_motor_age", w => {
                var m = Make<Munition>(); m.Data = GameDataStores.Data; m.Launch(Vector3.zero);
                m.SecondsSinceLaunch = 6; m.Motors[0].Advanced = 6;
                var controller = w.AttachMunitionPresentation(m, new WorldMotionState { Age = 6, Lifetime = 20 }); Step(controller);
                Assert(Math.Abs(m.Motors[0].Advanced - 6) < .001, "native motor age after reattach=" + m.Motors[0].Advanced);
            });
            run("fresh_delayed_stages_catch_up_with_bounded_steps", w => {
                Faults.DelayedMotors = true;
                var v = w.MakeView(WorldObjectKind.Munition, new WorldMotionState { Lifetime = 20, Age = 6 }); Assert(w.Apply(v), "initial");
                var m = (Munition)v.Native; Step(m.GetComponent<RemoteCampaignMissile>());
                Assert(Math.Abs(m.Motors[0].TimeSinceFired - 4.02f) < .001 && Math.Abs(m.Motors[1].TimeSinceFired - 2.02f) < .001
                    && m.Motors.All(motor => motor.Calls <= 3), "delayed stage burned waiting time or unbounded catch-up");
            });
            run("missile_exploded_survivor_rebuilds", w => {
                var v = w.MakeView(WorldObjectKind.Munition); Assert(w.Apply(v), "initial"); var old = (Munition)v.Native; old.HasExploded = true;
                Assert(w.Apply(v) && !ReferenceEquals(v.Native, old) && !((Munition)v.Native).HasExploded, "exploded survivor accepted");
            });
            run("healthy_movement_not_reset_by_audit", w => {
                foreach (var kind in new[] { WorldObjectKind.Munition, WorldObjectKind.Bullet }) {
                    var v = w.MakeView(kind, id: (ulong)(50 + (int)kind)); Assert(w.Apply(v), "initial");
                    v.Native.transform.position = new Vector3(123, 4, 5); if (v.Native is Bullet2 b) b.Position = v.Native.transform.position;
                    Assert(w.Apply(v) && v.Native.transform.position.x == 123, "audit reset legitimate movement");
                }
            });
            run("bullet_same_version_type_and_source", w => {
                var target = Make<Target>(); w._targets[7] = target;
                var v = w.MakeView(WorldObjectKind.Bullet, new WorldMotionState { Lifetime = 20, Source = 7 }); Assert(w.Apply(v), "initial");
                var old = (Bullet2)v.Native; old.Data = new BulletData { Name = "wrong" };
                Assert(w.Apply(v) && ((Bullet2)v.Native).Data == GameDataBullets.Data && !old.IsActive, "wrong bullet type retained");
                ((Bullet2)v.Native).FiredFrom = null;
                Assert(w.Apply(v) && ((Bullet2)v.Native).FiredFrom == target, "source drift retained");
            });
            run("bullet_factory_throw_cleans_selected_pool_slot", w => {
                Faults.ThrowBullet = true; var v = w.MakeView(WorldObjectKind.Bullet);
                try { w.Apply(v); } catch (InvalidOperationException) { }
                Assert(Bullet2Manager.LastBullet != null && !Bullet2Manager.LastBullet.IsActive, "pool allocation remained active");
            });
            run("store_factory_initialization_failure_cleans_allocation", w => {
                Faults.ThrowStoreInitialize = true; var v = w.MakeView(WorldObjectKind.Munition);
                for (int i = 0; i < 3; i++) { try { w.Apply(v); } catch (InvalidOperationException) { } }
                Assert(Bodies == 0 && v.Native == null, "store factory leaked " + Bodies);
            });
            run("pool_reassignment_cannot_retire_new_owner", w => {
                var first = w.MakeView(WorldObjectKind.Bullet); Assert(w.Apply(first), "initial"); var bullet = (Bullet2)first.Native;
                var second = w.MakeView(WorldObjectKind.Bullet, id: 21); Bullet2Manager.Reuse = bullet; Assert(w.Apply(second), "second");
                first.Native = bullet; w.Change(first, new WorldMotionState { Lifetime = 20, Terminal = 1 });
                Assert(w.Apply(first) && bullet.IsActive && ReferenceEquals(second.Native, bullet), "old view retired reused slot");
            });
            run("terminal_bullet_refusal_stays_pending_and_tracked", w => {
                var v = w.MakeView(WorldObjectKind.Bullet); Assert(w.Apply(v), "initial"); var bullet = (Bullet2)v.Native;
                Faults.RefuseInactive = true; w.Change(v, new WorldMotionState { Lifetime = 20, Terminal = 1 });
                Assert(!w.Apply(v) && w._bulletOwners.ContainsKey(bullet), "cleanup falsely verified or lost handle");
            });
            run("expiry_absence_never_recreates", w => {
                foreach (var kind in new[] { WorldObjectKind.Munition, WorldObjectKind.Bomblet, WorldObjectKind.Bullet, WorldObjectKind.Countermeasure }) {
                    var v = w.MakeView(kind, new WorldMotionState { Lifetime = 1, Age = 2 }, id: (ulong)(80 + (int)kind));
                    Assert(w.Apply(v) && v.Native == null, "expired body recreated: " + kind);
                }
            });
            run("terminal_cleanup_survives_clock_loss", w => {
                foreach (var kind in new[] { WorldObjectKind.Munition, WorldObjectKind.Bomblet, WorldObjectKind.Bullet, WorldObjectKind.Countermeasure }) {
                    w._inputs.HasClock = true; var v = w.MakeView(kind, id: (ulong)(90 + (int)kind)); Assert(w.Apply(v), "initial");
                    w.Change(v, new WorldMotionState { Lifetime = 20, Terminal = 1 }); w._inputs.HasClock = false;
                    Assert(!w.Apply(v) && v.Native == null && v.ApplicationDeferred, "terminal body survived missing clock: " + kind);
                }
            });
            run("historical_terminal_does_not_replay_effect", w => {
                var v = w.MakeView(WorldObjectKind.Munition, new WorldMotionState { Lifetime = 20, Terminal = 1, Event = 1, Effect = "impact" });
                Assert(w.Apply(v) && Faults.EffectsPlayed == 0 && v.LastEffect == 1, "late impact replayed");
            });
            run("terminal_cleanup_precedes_missing_effect_and_retries", w => {
                var v = w.MakeView(WorldObjectKind.Munition); Assert(w.Apply(v), "initial");
                w.Change(v, new WorldMotionState { Lifetime = 20, Terminal = 1, Event = 1, Effect = "impact" }); GameData.EffectsAvailable = false;
                Assert(!w.Apply(v) && v.Native == null && Bodies == 0 && v.ApplicationDeferred, "cleanup blocked or missing effect consumed");
                GameData.EffectsAvailable = true; w._inputs.HostTime += .1;
                Assert(w.Apply(v) && Faults.EffectsPlayed == 1 && v.LastEffect == 1, "recent missing effect not recovered");
                Assert(w.Apply(v) && Faults.EffectsPlayed == 1, "effect replayed");
            });
            run("obsolete_missing_effect_is_consumed_without_replay", w => {
                var v = w.MakeView(WorldObjectKind.Munition); Assert(w.Apply(v), "initial");
                w.Change(v, new WorldMotionState { Lifetime = 20, Terminal = 1, Event = 1, Effect = "impact" }); GameData.EffectsAvailable = false;
                w.Apply(v); w._inputs.HostTime += 1; GameData.EffectsAvailable = true;
                Assert(w.Apply(v) && Faults.EffectsPlayed == 0 && v.LastEffect == 1, "obsolete effect replayed");
            });
            run("catchup_suppresses_even_recent_effect", w => {
                var v = w.MakeView(WorldObjectKind.Munition); Assert(w.Apply(v), "initial");
                w._session.StateMachine.CurrentState = Core.GameState.CatchingUp;
                w.Change(v, new WorldMotionState { Lifetime = 20, Terminal = 1, Event = 1, Effect = "impact" });
                Assert(w.Apply(v) && Faults.EffectsPlayed == 0 && v.LastEffect == 1, "catch-up replayed terminal effect");
            });
            run("missing_bullet_effect_pool_retries_without_recreating_bullet", w => {
                var v = w.MakeView(WorldObjectKind.Bullet); Assert(w.Apply(v), "initial"); var bullet = v.Native;
                w.Change(v, new WorldMotionState { Lifetime = 20, Event = 1, Effect = "impact" });
                var pool = Bullet2Manager.Instance.SpawnedEffects["impact"]; Bullet2Manager.Instance.SpawnedEffects.Clear();
                Assert(!w.Apply(v) && v.ApplicationDeferred && ReferenceEquals(v.Native, bullet), "missing pool falsely applied");
                Bullet2Manager.Instance.SpawnedEffects["impact"] = pool;
                Assert(w.Apply(v) && v.LastEffect == 1 && Faults.EffectsPlayed == 1 && ReferenceEquals(v.Native, bullet), "pool recovery failed");
            });
            run("timed_fuze_airburst_at_expiry_plays_for_presented_bullet", w => {
                var v = w.MakeView(WorldObjectKind.Bullet, new WorldMotionState { Lifetime = 1.3f, Age = .2f, Vx = 20 });
                Assert(w.Apply(v), "initial");
                w.Change(v, new WorldMotionState { Lifetime = 1.3f, Age = 1.3f, Event = 1, Effect = "impact" });
                Assert(w.Apply(v) && v.LastEffect == 1 && Faults.EffectsPlayed == 1 && v.Native == null, "airburst at expiry was dropped");
            });
            run("coalesced_terminal_bullet_burst_plays_for_presented_bullet", w => {
                var v = w.MakeView(WorldObjectKind.Bullet, new WorldMotionState { Lifetime = 1.3f, Age = .2f, Vx = 20 });
                Assert(w.Apply(v), "initial");
                w.Change(v, new WorldMotionState { Lifetime = 1.3f, Age = 1.3f, Terminal = 1, Event = 1, Effect = "impact" });
                Assert(w.Apply(v) && v.LastEffect == 1 && Faults.EffectsPlayed == 1 && v.Native == null, "coalesced terminal burst was dropped");
            });
            run("timed_fuze_airburst_not_replayed_for_unpresented_bullet", w => {
                var v = w.MakeView(WorldObjectKind.Bullet, new WorldMotionState { Lifetime = 1.3f, Age = 1.3f, Event = 1, Effect = "impact" });
                Assert(w.Apply(v) && v.LastEffect == 1 && Faults.EffectsPlayed == 0, "late joiner replayed an airburst it never saw");
            });
            run("expired_predictions_scope_life_and_epoch", w => {
                w._session.Player.LoadoutEpoch = 2;
                foreach (uint seq in new uint[] { 1, 2 }) {
                    var state = new WorldMotionState { Epoch = seq, Lifetime = 20 };
                    w._predictedBullets[seq] = new BulletBody { Life = 1, State = state, BornAt = 10 };
                    w._predictedMunitions[seq] = new MunitionBody { Life = 1, State = state, BornAt = 10 };
                    w._predictedCountermeasures[seq] = new CountermeasureBody { Life = 1, State = state, PredictedAt = 10 };
                }
                w.UpdateCombat();
                Assert(w._predictedBullets.Keys.SequenceEqual(new uint[] { 2 }) && w._predictedMunitions.Keys.SequenceEqual(new uint[] { 2 })
                    && w._predictedCountermeasures.Keys.SequenceEqual(new uint[] { 2 }), "old epoch prediction survived");
                var old = w.MakeView(WorldObjectKind.Munition, new WorldMotionState { Lifetime = 20, Epoch = 1 });
                Assert(w.Apply(old) && old.Native != null, "accepted old epoch projectile removed");
            });
            run("old_epoch_shot_cannot_animate_new_gun", w => {
                w.World.Accept(new WorldRecord(w.Scope, 7, 1, WorldObjectKind.Aircraft, 2, 1, "plane", WorldActorState.Encode(true, 2), 10));
                w._targets[7] = Make<Target>();
                var v = w.MakeView(WorldObjectKind.Bullet, new WorldMotionState { Lifetime = 20, Epoch = 1, Source = 7, GunIndex = 0, BarrelIndex = 0 });
                Assert(w.Apply(v) && w._gunPresentation.Played == 0, "old epoch muzzle replayed");
            });
            Console.WriteLine("RESULT passed=" + passed + " failed=" + failed); return failed == 0 ? 0 : 1;
        }
    }
    internal class FakeInputs { internal bool HasClock = true; internal double HostTime = 10; }
    internal class FakeStates { internal void SendRecordReliably(WorldRecord record) { } }
    internal class FakeGunPresentation
    {
        internal int Played;
        internal void PlaySource(WorldRecord record, WorldMotionState state, ulong peer, Func<ulong, WorldRecord> source, Func<WorldRecord, int, Gun2> gun, float now) { Played++; }
        internal void Update(float now) { }
    }
}

internal static class Faults
{
    internal static bool ThrowLaunch, ThrowBullet, RefuseInactive, ThrowStoreInitialize, DelayedMotors;
    internal static int EffectsPlayed;
    internal static void Reset() { ThrowLaunch = ThrowBullet = RefuseInactive = ThrowStoreInitialize = DelayedMotors = false; EffectsPlayed = 0; Bullet2Manager.Reuse = Bullet2Manager.LastBullet = null; }
}
namespace UnityEngine
{
    public class Object
    {
        public bool Destroyed; internal Func<Object> Factory;
        public static bool operator ==(Object a, Object b) => (ReferenceEquals(a, null) || a.Destroyed) ? ReferenceEquals(b, null) || b.Destroyed : ReferenceEquals(a, b);
        public static bool operator !=(Object a, Object b) => !(a == b);
        public override bool Equals(object o) => ReferenceEquals(this, o);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
        public static T Instantiate<T>(T original) where T : Object
        { if (original == null) throw new ArgumentNullException(); return (T)original.Factory(); }
        public static T Instantiate<T>(T original, Vector3 position, Quaternion rotation) where T : Object
        { var result = Instantiate(original); if (result is GameObject g) g.transform.SetPositionAndRotation(position, rotation); Faults.EffectsPlayed++; return result; }
        public static void Destroy(Object value)
        {
            if (value == null) return; value.Destroyed = true;
            if (value is GameObject g) { g.SetActive(false); foreach (var component in g.Components) component.Destroyed = true; }
        }
    }
    public class GameObject : Object
    {
        internal static readonly List<GameObject> All = new List<GameObject>();
        internal readonly List<Component> Components = new List<Component>();
        internal bool IsPrefab; public bool activeInHierarchy = true; public Transform transform;
        public GameObject() { transform = new Transform { gameObject = this }; Components.Add(transform); All.Add(this); }
        public void SetActive(bool value) { activeInHierarchy = value; }
        public T AddComponent<T>() where T : Component, new() { var c = new T { gameObject = this }; Components.Add(c); return c; }
        public T GetComponent<T>() where T : Component => Components.OfType<T>().FirstOrDefault(c => c != null);
        public T[] GetComponents<T>() where T : Component => Components.OfType<T>().Where(c => c != null).ToArray();
    }
    public class Component : Object
    {
        public GameObject gameObject; public Transform transform => gameObject.transform;
        public T GetComponent<T>() where T : Component => gameObject.GetComponent<T>();
        public T[] GetComponentsInChildren<T>(bool includeInactive = false) where T : Component => gameObject.GetComponents<T>();
    }
    public class MonoBehaviour : Component { public bool enabled = true; }
    public class Collider : MonoBehaviour { }
    public class Rigidbody : Component { }
    public class PhysicMaterial : Object { }
    public class Transform : Component { public Vector3 position; public Quaternion rotation = Quaternion.identity; public void SetPositionAndRotation(Vector3 p, Quaternion q) { position = p; rotation = q; } }
    public class ParticleSystem : Component { public bool isPlaying; public void Play() { isPlaying = true; } }
    public struct Vector3
    {
        public float x, y, z; public Vector3(float a, float b, float c) { x = a; y = b; z = c; }
        public static Vector3 zero => new Vector3();
        public static Vector3 operator +(Vector3 a, Vector3 b) => new Vector3(a.x + b.x, a.y + b.y, a.z + b.z);
        public static Vector3 operator *(Vector3 a, float b) => new Vector3(a.x * b, a.y * b, a.z * b);
    }
    public struct Quaternion { public float x, y, z, w; public Quaternion(float a, float b, float c, float d) { x = a; y = b; z = c; w = d; } public static Quaternion identity => new Quaternion(0, 0, 0, 1); }
    public static class Time { public static float fixedTime, unscaledTime, fixedDeltaTime = .02f; }
    public static class Mathf { public static float Max(float a, float b) => Math.Max(a, b); }
    public static class Physics { public static Vector3 gravity = new Vector3(0, -9.81f, 0); }
    public static class Resources
    {
        public static bool Available = true;
        public static T Load<T>(string path) where T : Object
        {
            if (!Available) return null;
            var g = new GameObject { IsPrefab = true };
            if (typeof(T) == typeof(GameObject)) { g.Factory = () => { var spawned = new GameObject(); spawned.AddComponent<Bomblet>(); return spawned; }; return (T)(Object)g; }
            if (typeof(T) == typeof(Store)) { var store = g.AddComponent<Munition>(); store.Factory = () => new GameObject().AddComponent<Munition>(); return (T)(Object)store; }
            if (typeof(T) == typeof(Flare)) { var f = g.AddComponent<Flare>(); f.Factory = () => new GameObject().AddComponent<Flare>(); return (T)(Object)f; }
            var c = g.AddComponent<Chaff>(); c.Factory = () => new GameObject().AddComponent<Chaff>(); return (T)(Object)c;
        }
    }
}
namespace HarmonyLib
{
    public static class AccessTools
    {
        public delegate ref F FieldRef<T, F>(T instance);
        public static FieldRef<T, F> FieldRefAccess<T, F>(string name)
        {
            var field = typeof(T).GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field == null) throw new MissingFieldException(typeof(T).Name, name);
            var method = new DynamicMethod("ref_" + name, typeof(F).MakeByRefType(), new[] { typeof(T) }, typeof(AccessTools), true);
            var il = method.GetILGenerator(); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldflda, field); il.Emit(OpCodes.Ret);
            return (FieldRef<T, F>)method.CreateDelegate(typeof(FieldRef<T, F>));
        }
    }
}
namespace Falcon
{
    public static class GameDataStores
    {
        public static StoreData Data; public static StoreData GetByName(string name) => Data;
        public static Store SpawnStore(string name) {
            var m = new GameObject().AddComponent<Munition>();
            TCAMultiplayer.Sync.NativeWorldReplication.OnStoreAllocation(m);
            if (Faults.ThrowStoreInitialize) throw new InvalidOperationException("store init fault");
            m.Data = Data;
            if (Faults.DelayedMotors) m.Motors = new List<Motor> { new Motor { IsPrimed = true, Delay = 2 }, new Motor { IsPrimed = true, Delay = 4 } };
            return m;
        }
    }
    public static class GameDataBullets { public static BulletData Data; public static BulletData GetByName(string name) => Data; }
    public static class GameData
    {
        public static bool EffectsAvailable;
        public static GameObject GetResource(string name) => !EffectsAvailable ? null : new GameObject { IsPrefab = true, Factory = () => new GameObject() };
    }
    public class Viewable { public void UpdateStats(Vector3 p, Vector3 v, Vector3 a, float b) { } }
}
namespace Falcon.World { public static class FloatingOrigin { public static Vector3 TotalOffset; } }
namespace Falcon.Stores
{
    public class StoreData { public string Name; }
    public class Store : MonoBehaviour { public StoreData Data; }
    public class Motor {
        public float Advanced, Delay, TimeSincePrimed, TimeSinceFired; public bool IsPrimed, IsFired; public int Calls;
        public float TimeUntilFire => Delay - TimeSincePrimed;
        public void Update(float delta, Vector3 velocity) {
            Advanced += delta; Calls++;
            if (IsPrimed) { TimeSincePrimed += delta; if (TimeUntilFire <= 0) { IsPrimed = false; IsFired = true; } }
            if (IsFired) TimeSinceFired += delta;
        }
    }
    public class Seeker { public bool IsTracking { get; set; } }
    public class Munition : Store
    {
        public Vector3 position, velocity; public Quaternion rotation = Quaternion.identity;
        public float SecondsSinceLaunch { get; set; } public bool IsLaunched { get; set; } public bool HasExploded { get; set; }
        public Target Ownship, Target; public Seeker Seeker = new Seeker(); public bool HasSeeker = true;
        public List<Motor> Motors = new List<Motor> { new Motor() }; public Viewable Viewable = new Viewable(); public int Launches;
        public void Launch(Vector3 v) { Launches++; IsLaunched = true; position = transform.position; rotation = transform.rotation; velocity = v; if (Faults.ThrowLaunch) throw new InvalidOperationException("launch fault"); }
        public void SetTarget(Target target) { Target = target; }
        public Vector3 GetUnityPosition() => position; public Vector3 GetVelocity() => velocity; public Quaternion GetRotation() => rotation;
    }
    public class Bomblet : MonoBehaviour
    {
        public Vector3 Position, Velocity; public Target OwnShip; public StoreData storeData; public bool IsLaunched;
        public void Launch(StoreData data, Target owner, Vector3 p, Vector3 v) { storeData = data; OwnShip = owner; Position = p; Velocity = v; IsLaunched = true; if (Faults.ThrowLaunch) throw new InvalidOperationException("bomblet fault"); }
    }
}
namespace Falcon.Targeting
{
    public class Target : Component { }
    public class Flare : MonoBehaviour
    {
        public Vector3 velocity; public float timeSinceLaunch, TimeToLive = 15; public bool isFired;
        public void FireFlare(Vector3 v) { isFired = true; velocity = v; if (Faults.ThrowLaunch) throw new InvalidOperationException("flare fault"); }
    }
    public class Chaff : MonoBehaviour
    {
        public Vector3 velocity; public float timeSinceLaunch, TimeToLive = 15; public bool isFired;
        public void FireChaff(Vector3 v) { isFired = true; velocity = v; if (Faults.ThrowLaunch) throw new InvalidOperationException("chaff fault"); }
    }
}
namespace Falcon.Weapons
{
    public class BulletData { public string Name; }
    public class Gun2 { }
    public class Bullet2 : MonoBehaviour
    {
        public BulletData Data; public Target FiredFrom; public Vector3 Position, Velocity;
        public float Gravity, FlightTime, Lifespan; public bool IsActive, HasRicocheted;
        public void SetInactive() { if (Faults.RefuseInactive) return; IsActive = false; gameObject.SetActive(false); }
        public static (Vector3, Vector3) RunBulletMotion(Vector3 p, Vector3 v, float g, float elapsed) => (p + v * elapsed, v);
    }
    public class RingBuffer<T> { public T[] Data; public int Index; public T GetNextAvailable() { int n = Index; Index = (Index + 1) % Data.Length; return Data[n]; } }
    public class Bullet2Manager : MonoBehaviour
    {
        public static Bullet2Manager Instance; public static Bullet2 Reuse, LastBullet;
        public bool IsInitialized = true; public Dictionary<string, RingBuffer<ParticleSystem>> SpawnedEffects = new Dictionary<string, RingBuffer<ParticleSystem>>();
        public Bullet2 FireBullet(Target source, BulletData data, string type, Vector3 p, Vector3 v, Collider[] colliders, Rigidbody[] bodies)
        {
            if (!IsInitialized) return null;
            var b = Reuse ?? new GameObject().AddComponent<Bullet2>(); Reuse = null; LastBullet = b;
            TCAMultiplayer.Sync.NativeWorldReplication.OnPoolAllocation(b);
            b.Data = data; b.FiredFrom = source; b.Position = p; b.Velocity = v; b.IsActive = true; b.gameObject.SetActive(true);
            if (Faults.ThrowBullet) throw new InvalidOperationException("bullet fault"); return b;
        }
        public void SpawnEffect(string name, Vector3 position, Quaternion rotation)
        {
            if (!IsInitialized || !SpawnedEffects.TryGetValue(name, out var pool)) return;
            var effect = pool.GetNextAvailable(); effect.transform.SetPositionAndRotation(position, rotation); effect.gameObject.SetActive(true); effect.Play(); Faults.EffectsPlayed++;
        }
    }
}
namespace Falcon.Vehicles { }
namespace Falcon.UniversalAircraft { }
namespace TCAMultiplayer.Patches { }
namespace TCAMultiplayer.Combat { }
namespace TCAMultiplayer.Game
{
    public class FloatingOriginService { public Vector3 AbsoluteToLocal(double x, double y, double z) => new Vector3((float)x, (float)y, (float)z); }
}
namespace TCAMultiplayer.Core
{
    public enum GameState { InFlight, CatchingUp }
    public class GameStateMachine { public GameState CurrentState; }
    public class PlayerInfo { public uint LifeId = 1, LoadoutEpoch = 1; }
    public class GameSession { public bool IsHost; public ulong LocalPeerId = 1; public PlayerInfo Player = new PlayerInfo(); public GameStateMachine StateMachine = new GameStateMachine(); public PlayerInfo GetLocalPlayer() => Player; }
    public static class Log { public static void Warning(string a, string b) { } public static void Debug(string a, string b) { } }
}
namespace TCAMultiplayer.Protocol
{
    public struct CampaignEntityStatePacket { public bool IsAlive; }
    public static class PacketSerializer { public static CampaignEntityStatePacket DeserializeCampaignEntityState(byte[] bytes) => new CampaignEntityStatePacket { IsAlive = bytes[0] != 0 }; }
    public struct MissileLaunchPacket { public ulong OwnerTargetId, TargetId; public bool IsTracking, HasFlightState; public float SecondsSinceLaunch, LaunchVelX, LaunchVelY, LaunchVelZ; public double LaunchPosX, LaunchPosY, LaunchPosZ; }
    public struct MissilePositionSyncPacket { public bool HasFlightState; public float SecondsSinceLaunch, VelX, VelY, VelZ, RotX, RotY, RotZ, RotW; public double PosX, PosY, PosZ; }
    internal class WorldActorState
    {
        public bool Alive; public uint LoadoutEpoch;
        internal static byte[] Encode(bool alive, uint epoch) => new byte[] { (byte)(alive ? 1 : 0), (byte)epoch };
        internal static WorldActorState Deserialize(byte[] bytes) => bytes == null || bytes.Length != 2 ? null : new WorldActorState { Alive = bytes[0] != 0, LoadoutEpoch = bytes[1] };
    }
}
#endif
