#if BULLET_LIFETIME_CLOCK_FIXTURE
// Standalone managed boundaries. The runner supplies exact production methods;
// tests never construct BulletBody or assign its accepted-state clock anchor.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Falcon;
using Falcon.Targeting;
using Falcon.Weapons;
using TCAMultiplayer.Protocol;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private readonly Core.GameSession _session = new Core.GameSession();
        private readonly FakeInputs _inputs = new FakeInputs();
        private readonly Game.FloatingOriginService _origin = new Game.FloatingOriginService();
        private readonly ReplicatedWorld World;
        private WorldScope Scope => World.Scope;
        internal bool Active => !_disposed && Scope.IsValid;
        private bool _disposed, _materializingBullet, _bulletEffectFailureReported;
        private readonly Dictionary<ulong, View> _views = new Dictionary<ulong, View>();
        private readonly Dictionary<ulong, Target> _targets = new Dictionary<ulong, Target>();
        private readonly Dictionary<Bullet2, BulletBody> _bulletOwners = new Dictionary<Bullet2, BulletBody>();
        private readonly Dictionary<ulong, BulletBody> _bullets = new Dictionary<ulong, BulletBody>();
        private readonly Dictionary<uint, BulletBody> _predictedBullets = new Dictionary<uint, BulletBody>();
        private readonly Dictionary<ulong, double> _retireAt = new Dictionary<ulong, double>();
        private readonly FakeStates _states = new FakeStates();
        private readonly FakeGunPresentation _gunPresentation = new FakeGunPresentation();
        private static Action<Bullet2> _captureBulletAllocation;
        private WorldInput _currentShot;
        private uint _predictedShotSequence;
        private Gun2 _capturingGun;
        private int _capturingGunIndex = -1, _capturingBarrelIndex = -1;
        private int NativeChecks, NativeMismatches, NativeRepairs;
        private static bool BulletManagerReady(Bullet2Manager manager) => manager.IsInitialized;
        private static Dictionary<string, RingBuffer<ParticleSystem>> BulletEffects(Bullet2Manager manager) => manager.SpawnedEffects;
        private static ParticleSystem[] BulletEffectSlots(RingBuffer<ParticleSystem> pool) => pool.Data;
        private static int BulletEffectIndex(RingBuffer<ParticleSystem> pool) => pool.Index;
        private Target ResolveTarget(ulong id) => _targets.TryGetValue(id, out var target) && target != null ? target : null;
        private ulong ResolveTargetId(Target target) => _targets.FirstOrDefault(p => ReferenceEquals(p.Value, target)).Key;
        private Gun2 ResolveSourceGun(WorldRecord record, int index) => new Gun2();
        private bool AmmoBeltPredictionMatches(Bullet2 bullet, string archetype) => bullet.Data?.Name == archetype;
        // Same boundary as NativeBulletAllocationCapture.Before; allocation and
        // post-fire capture are invoked by the instrumented native factory.
        internal static void OnPoolAllocation(Bullet2 bullet) => _captureBulletAllocation?.Invoke(bullet);
        private bool TryApply(View view) => ApplyBullet(view);
        private bool Apply(View view) => ApplyAndVerify(view, _inputs.HostTime);

        private NativeWorldReplication(bool host = false)
        {
            _session.IsHost = host;
            World = new ReplicatedWorld(host, new WorldScope(11, 1), () => _inputs.HostTime);
            Bullet2Manager.Created = CaptureBullet;
        }
        private static T Make<T>() where T : Component, new() => new GameObject().AddComponent<T>();
        private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
        private static void Equal(float expected, float actual, string message)
            => Assert(expected == actual, message + ": expected=" + F(expected) + " actual=" + F(actual));
        private static string F(float value) => value.ToString("R", CultureInfo.InvariantCulture);
        private static float Adjacent(float value, int delta)
            => BitConverter.ToSingle(BitConverter.GetBytes(BitConverter.ToInt32(BitConverter.GetBytes(value), 0) + delta), 0);
        private static WorldMotionState Motion(float age = .2f, float lifetime = 1.3f)
            => new WorldMotionState { Age = age, Lifetime = lifetime, Vx = 20, Gravity = 1 };
        private View Accept(WorldRecord record)
        {
            Assert(World.Accept(record), "canonical record rejected");
            if (!_views.TryGetValue(record.Id, out var view)) _views[record.Id] = view = new View();
            view.Record = record; return view;
        }
        private View New(WorldMotionState state = null, ulong id = 20, double capturedAt = 100, ulong owner = 2, uint life = 1)
            => Accept(new WorldRecord(Scope, id, 1, WorldObjectKind.Bullet, owner, life, "test", (state ?? Motion()).Serialize(), capturedAt));
        private void Change(View view, WorldMotionState state, double capturedAt)
        {
            var r = view.Record;
            Assert(ReferenceEquals(Accept(new WorldRecord(r.Scope, r.Id, r.Version + 1, r.Kind,
                r.Owner, r.Life, r.Archetype, state.Serialize(), capturedAt)), view), "view replaced");
        }
        private Target AddSource(uint life = 1, uint epoch = 1)
        {
            var state = WorldActorState.Encode(true, epoch);
            var record = _session.IsHost ? World.Create(WorldObjectKind.Aircraft, 1, life, "aircraft", state)
                : new WorldRecord(Scope, 7, 1, WorldObjectKind.Aircraft, 1, life, "aircraft", state, _inputs.HostTime);
            if (!_session.IsHost) Assert(World.Accept(record), "source rejected");
            var target = Make<Target>(); _targets[record.Id] = target; return target;
        }
        private Bullet2 Predict(float age = .2f, uint request = 7)
        {
            var source = AddSource(); _predictedShotSequence = request;
            Bullet2Manager.Created = CaptureBullet;
            var bullet = Bullet2Manager.Instance.FireBullet(source, GameDataBullets.Data, "test", new Vector3(), new Vector3(20, 0, 0),
                Array.Empty<Collider>(), Array.Empty<Rigidbody>());
            // Actual native prediction is captured at fire (age zero), then steps.
            StepBullet(bullet, age);
            return bullet;
        }
        private void ExpectThrow(Action action)
        {
            bool threw = false; try { action(); } catch (InvalidOperationException) { threw = true; }
            Assert(threw, "fault was not exercised");
        }
        private static void Trace(string label, Bullet2 old, View view, NativeWorldReplication world)
        {
            Console.WriteLine("TRACE " + label + " host=" + world._inputs.HostTime.ToString("R", CultureInfo.InvariantCulture)
                + " captured=" + view.Record.CapturedAt.ToString("R", CultureInfo.InvariantCulture)
                + " oldSlot=" + old.Slot + " oldActive=" + old.IsActive + " oldAge=" + F(old.FlightTime)
                + " currentSlot=" + (view.Native as Bullet2)?.Slot + " allocations=" + Faults.Allocations
                + " mismatches=" + world.NativeMismatches + " repairs=" + world.NativeRepairs);
        }
        private static void Reset()
        {
            Faults.Reset(); Time.fixedDeltaTime = .02f; Time.unscaledTime = 100;
            GameDataBullets.Data = new BulletData { Name = "test", Lifetime = 1.3f };
            Bullet2Manager.Instance = Make<Bullet2Manager>();
            Bullet2Manager.Instance.SpawnedEffects["impact"] = new RingBuffer<ParticleSystem> { Data = new[] { Make<ParticleSystem>() } };
        }
        private static int Main()
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            int passed = 0, failed = 0;
            Action<string, Action<NativeWorldReplication>> run = (name, test) => {
                Reset(); var w = new NativeWorldReplication();
                try { test(w); passed++; Console.WriteLine("PASS " + name); }
                catch (Exception ex) { failed++; Console.WriteLine("FAIL " + name + ": " + ex.GetBaseException().Message); }
            };
            run("near_ttl_actual_step_then_apply_no_false_repair", w => {
                var v = w.New(Motion(1.28f)); Assert(w.Apply(v), "initial application"); var b = (Bullet2)v.Native;
                int allocations = Faults.Allocations; w._inputs.HostTime = 100.0186;
                w.StepBullet(b, .0203f); bool liveAfterStep = b.IsActive; float steppedAge = b.FlightTime;
                Trace("nearTTL_beforeAudit", b, v, w);
                Assert(w.Apply(v), "same-version audit"); Trace("nearTTL_afterAudit", b, v, w);
                Assert(liveAfterStep && ReferenceEquals(v.Native, b) && Faults.Allocations == allocations && w.NativeMismatches == 0,
                    "local step expired a still-live canonical bullet; steppedAge=" + F(steppedAge));
                Equal(1.28f + (float)(100.0186 - 100), b.FlightTime, "canonical age");
            });
            foreach (float remaining in new[] { .00000064f, .00001f, .0005f, .0014f, .002766f }) {
                float sample = remaining;
                run("near_ttl_remaining_" + F(sample), w => {
                    var v = w.New(Motion(1.28f)); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                    w._inputs.HostTime = 100 + (double)(1.3f - sample - 1.28f);
                    w.StepBullet(b, .023f); bool live = b.IsActive;
                    Assert(w.Apply(v), "audit"); Trace("remaining=" + F(sample), b, v, w);
                    Assert(live && ReferenceEquals(v.Native, b) && Faults.Allocations == 1 && w.NativeMismatches == 0,
                        "premature local expiration caused allocation/repair");
                });
            }
            run("accepted_expiry_step_then_repeated_audit_never_reactivates", w => {
                var v = w.New(Motion(1.28f)); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                w._inputs.HostTime = 100.021; w.StepBullet(b, .0001f); bool expiredByStep = !b.IsActive;
                for (int i = 0; i < 10; i++) { Assert(w.Apply(v), "expired audit"); w.StepBullet(b, .1f); }
                Trace("acceptedExpiry", b, v, w);
                Assert(expiredByStep && v.Native == null && Faults.Allocations == 1 && !b.IsActive && w.NativeMismatches == 0,
                    "accepted clock expiry did not remain absent");
            });
            foreach (int direction in new[] { -1, 0, 1 }) {
                int d = direction;
                run("float_ttl_boundary_ulp_" + d, w => {
                    var v = w.New(Motion(0)); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                    float age = Adjacent(1.3f, d); w._inputs.HostTime = 100 + (double)age;
                    w.StepBullet(b, .02f); bool activeAfterStep = b.IsActive;
                    Equal(age, b.FlightTime, "step boundary age"); Assert(w.Apply(v), "audit");
                    Assert(activeAfterStep == (d < 0), "step disagrees with exact float lifetime boundary");
                    Assert((v.Native != null) == (d < 0) && Faults.Allocations == 1, "audit disagrees with boundary");
                });
            }
            run("negative_elapsed_clamps_to_captured_age", w => {
                w._inputs.HostTime = 99.5; var v = w.New(Motion(.4f)); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                w.StepBullet(b, .2f); Equal(.4f, b.FlightTime, "future anchor must not accumulate dt");
                Assert(w.Apply(v) && ReferenceEquals(b, v.Native), "future anchor audit");
            });
            run("same_host_time_many_steps_do_not_mutate_accepted_age", w => {
                var v = w.New(Motion(.4f)); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                byte[] payload = (byte[])v.Record.Payload.Clone();
                for (int i = 0; i < 40; i++) { w.StepBullet(b, .02f); Assert(w.Apply(v), "audit"); }
                Equal(.4f, b.FlightTime, "clock plateau"); Equal(.4f, w._bullets[v.Record.Id].State.Age, "state alias mutated");
                Assert(payload.SequenceEqual(v.Record.Payload) && ReferenceEquals(b, v.Native) && w.NativeMismatches == 0, "state/payload drift");
            });
            run("different_host_intervals_override_local_step_interval", w => {
                var v = w.New(Motion(.2f, 5)); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                foreach (double host in new[] { 100.02, 100.02, 100.07, 100.8, 101.0 }) {
                    w._inputs.HostTime = host; w.StepBullet(b, .013f);
                    Equal(.2f + (float)(host - 100), b.FlightTime, "irregular clock step");
                }
                Assert(w.Apply(v) && Faults.Allocations == 1, "stable accepted instance");
            });
            run("capture_prediction_local_dt_then_real_confirmation_adopts_clock", w => {
                var b = w.Predict(); Assert(w._predictedBullets.ContainsKey(7), "capture did not predict");
                w._inputs.HostTime = 100.1; w.StepBullet(b, .3f); Equal(.5f, b.FlightTime, "unconfirmed prediction clock changed");
                var p = Motion(.4f); p.Source = 7; p.Request = 7; p.Epoch = 1;
                var v = w.New(p, owner: 1, capturedAt: 100.05); Assert(w.Apply(v), "confirmation");
                Assert(ReferenceEquals(b, v.Native) && !w._predictedBullets.ContainsKey(7), "prediction was not adopted");
                w._inputs.HostTime = 100.12; w.StepBullet(b, .7f);
                Equal(.4f + (float)(100.12 - 100.05), b.FlightTime, "adoption failed to install captured clock");
                Assert(b.IsActive && Faults.Allocations == 1, "adopted prediction retired/recreated");
            });
            run("terminal_confirmation_retires_actual_prediction", w => {
                var b = w.Predict(); var p = Motion(.3f); p.Source = 7; p.Request = 7; p.Epoch = 1; p.Terminal = 1;
                var v = w.New(p, owner: 1); Assert(w.Apply(v), "terminal confirmation");
                Assert(!b.IsActive && v.Native == null && !w._predictedBullets.ContainsKey(7) && Faults.Allocations == 1, "prediction survived terminal");
            });
            foreach (string mismatch in new[] { "life", "epoch", "data", "owner" }) {
                string which = mismatch;
                run("prediction_confirmation_rejects_wrong_" + which, w => {
                    var b = w.Predict();
                    if (which == "data") b.Data = new BulletData { Name = "wrong" };
                    var p = Motion(.3f); p.Source = 7; p.Request = 7; p.Epoch = which == "epoch" ? 2u : 1u;
                    var v = w.New(p, owner: which == "owner" ? 2ul : 1ul, life: which == "life" ? 2u : 1u);
                    Assert(w.Apply(v) && !ReferenceEquals(b, v.Native), "mismatched prediction adopted");
                    if (which == "life") w._session.Player.LifeId = 2;
                    if (which == "epoch") w._session.Player.LoadoutEpoch = 2;
                    if (which == "owner") w._inputs.HostTime = 102.1;
                    w.UpdateBullets(); Assert(!b.IsActive && !w._predictedBullets.ContainsKey(7), "invalid prediction not retired");
                });
            }
            run("clock_unknown_defers_allocation_until_known", w => {
                w._inputs.HasClock = false; var v = w.New();
                Assert(!w.Apply(v) && v.Application.Deferred && Faults.Allocations == 0, "unknown clock verified/spawned");
                w._inputs.HasClock = true; Assert(w.Apply(v) && Faults.Allocations == 1, "known clock did not recover");
            });
            run("clock_unknown_keeps_prediction_and_untracked_local_dt", w => {
                w._inputs.HasClock = false; var b = w.Predict(); w.StepBullet(b, .3f); Equal(.5f, b.FlightTime, "prediction dt");
                var untracked = Make<Bullet2>(); untracked.IsActive = true; untracked.Lifespan = 2;
                w.StepBullet(untracked, .25f); Equal(.25f, untracked.FlightTime, "untracked dt");
            });
            run("accepted_clock_loss_falls_back_then_reacquires_actual_anchor", w => {
                var v = w.New(Motion(.2f)); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                w._inputs.HasClock = false; w.StepBullet(b, .3f); Equal(.5f, b.FlightTime, "unknown accepted clock must use dt");
                Assert(!w.Apply(v) && v.Application.Deferred, "unknown clock verified");
                w._inputs.HasClock = true; w._inputs.HostTime = 100.1; w.StepBullet(b, .2f);
                Equal(.2f + (float)(100.1 - 100), b.FlightTime, "clock did not recover"); Assert(w.Apply(v), "reacquire");
            });
            run("terminal_with_clock_unknown_retires_but_defers_verification", w => {
                var v = w.New(); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                var p = Motion(); p.Terminal = 1; ChangeAtCurrent(w, v, p); w._inputs.HasClock = false;
                Assert(!w.Apply(v) && !b.IsActive && v.Native == null && v.Application.Deferred, "terminal clock gate");
                w._inputs.HasClock = true; Assert(w.Apply(v) && Faults.Allocations == 1, "terminal reactivated");
            });
            run("native_host_and_inactive_adapter_leave_step_to_native", w => {
                var b = Make<Bullet2>(); b.IsActive = true; b.Lifespan = 1.3f; b.FlightTime = .4f;
                w._session.IsHost = true; Assert(w.StepBullet(b, .2f), "host step intercepted"); Equal(.4f, b.FlightTime, "host mutated");
                w._session.IsHost = false; w._disposed = true; Assert(w.StepBullet(b, .2f), "inactive adapter intercepted"); Equal(.4f, b.FlightTime, "disposed mutated");
            });
            run("untracked_client_slot_keeps_local_dt", w => {
                var b = Make<Bullet2>(); b.IsActive = true; b.Lifespan = 1.3f; b.FlightTime = 1.28f;
                Assert(!w.StepBullet(b, .0203f) && !b.IsActive, "untracked slot adopted canonical clock");
            });
            foreach (string kind in new[] { "inactive", "destroyed", "wrong_data", "disabled", "inactive_root", "nan_motion" }) {
                string damage = kind;
                run("early_" + damage + "_still_repairs", w => {
                    var v = w.New(); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                    if (damage == "inactive") b.SetInactive();
                    if (damage == "destroyed") b.Destroyed = true;
                    if (damage == "wrong_data") b.Data = new BulletData { Name = "wrong" };
                    if (damage == "disabled") b.enabled = false;
                    if (damage == "inactive_root") b.gameObject.SetActive(false);
                    if (damage == "nan_motion") b.Position = new Vector3(float.NaN, 0, 0);
                    Assert(w.Apply(v), "repair failed"); var repaired = (Bullet2)v.Native;
                    Assert(repaired != null && repaired.IsActive && repaired.enabled && repaired.gameObject.activeInHierarchy
                        && ReferenceEquals(repaired.Data, GameDataBullets.Data) && !float.IsNaN(repaired.Position.x), "native drift survived");
                    Assert(w.NativeMismatches == 1 && w.NativeRepairs == 1, "drift hidden from shared receipts");
                    if (damage == "destroyed") Assert(!b.gameObject.activeInHierarchy, "destroyed component root leaked");
                });
            }
            run("early_inactive_refusing_retirement_does_not_verify_or_duplicate", w => {
                var v = w.New(); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                b.IsActive = false; Faults.RefuseInactive = true;
                Assert(!w.Apply(v) && v.Application.Pending && Faults.Allocations == 1, "refused retirement bypassed");
                Faults.RefuseInactive = false; Assert(w.Apply(v) && Faults.Allocations == 2, "retirement recovery");
            });
            run("reused_pool_old_terminal_cannot_retire_new_canonical_owner", w => {
                var old = w.New(); Assert(w.Apply(old), "first"); var b = (Bullet2)old.Native;
                Bullet2Manager.Reuse = b; var next = w.New(Motion(.5f), id: 21, capturedAt: 100);
                Assert(w.Apply(next) && ReferenceEquals(b, next.Native) && old.Native == null, "actual release/reuse failed");
                var terminal = Motion(); terminal.Terminal = 1; ChangeAtCurrent(w, old, terminal); old.Native = b; // stale external alias
                Assert(w.Apply(old) && b.IsActive && ReferenceEquals(w._bulletOwners[b], w._bullets[21]), "old record retired foreign owner");
                w._inputs.HostTime = 100.1; w.StepBullet(b, .7f); Equal(.5f + (float)(100.1 - 100), b.FlightTime, "reused slot kept old anchor");
            });
            run("foreign_native_capture_releases_old_record_without_retiring_slot", w => {
                var v = w.New(); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                w.CaptureBullet(b); Assert(v.Native == null && !w._bullets.ContainsKey(v.Record.Id), "actual recapture failed to release");
                v.Native = b; Assert(w.Apply(v), "old view repair");
                Assert(b.IsActive && !ReferenceEquals(v.Native, b) && w._bulletOwners[b].Id == 0, "repair stole foreign native ownership");
                float age = b.FlightTime; w.StepBullet(b, .1f); Equal(age + .1f, b.FlightTime, "foreign native did not use dt");
            });
            run("stale_scope_version_life_owner_and_epoch_do_not_cross_identity", w => {
                var v = w.New(); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native; var r = v.Record;
                foreach (var forged in new[] {
                    new WorldRecord(new WorldScope(12, 1), r.Id, 2, r.Kind, r.Owner, r.Life, r.Archetype, r.Payload, 100),
                    new WorldRecord(new WorldScope(11, 2), r.Id, 2, r.Kind, r.Owner, r.Life, r.Archetype, r.Payload, 100),
                    new WorldRecord(r.Scope, r.Id, 2, r.Kind, r.Owner, 2, r.Archetype, r.Payload, 100),
                    new WorldRecord(r.Scope, r.Id, 2, r.Kind, 99, r.Life, r.Archetype, r.Payload, 100),
                    new WorldRecord(r.Scope, r.Id, 1, r.Kind, r.Owner, r.Life, r.Archetype, r.Payload, 100) }) {
                    Assert(!w.World.Accept(forged), "invalid identity accepted");
                    Assert(!w.Apply(new View { Record = forged, Native = b }), "noncanonical view applied");
                }
                var state = Motion(.3f); state.Epoch = 2; ChangeAtCurrent(w, v, state);
                Assert(w.Apply(v), "new version"); Assert(!w.World.Accept(r), "reordered old version accepted");
                Equal(2, w._bullets[r.Id].State.Epoch, "epoch regressed");
                Assert(b.IsActive && ReferenceEquals(b, v.Native) && Faults.Allocations == 1, "invalid identity touched native slot");
            });
            run("repeated_terminal_delayed_terminal_and_old_live_record_stay_absent", w => {
                var v = w.New(); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native; var old = v.Record;
                var p = Motion(.2f); p.Terminal = 1; p.Event = 4; p.Effect = "impact";
                ChangeAtCurrent(w, v, p);
                for (int i = 0; i < 8; i++) { Assert(w.Apply(v), "terminal audit"); w.StepBullet(b, .1f); }
                w._inputs.HostTime = 103; ChangeAtCurrent(w, v, p); Assert(w.Apply(v), "delayed recaptured terminal");
                Assert(!w.World.Accept(old) && !b.IsActive && v.Native == null && Faults.Allocations == 1 && Faults.EffectsPlayed == 0,
                    "terminal replay, effect replay or reactivation");
            });
            foreach (string recapture in new[] { "ricochet", "lifetime", "impact" }) {
                string trigger = recapture;
                run("actual_host_" + trigger + "_recapture_replaces_age_and_anchor", w => {
                    var host = new NativeWorldReplication(true); var source = host.AddSource();
                    Bullet2Manager.Created = host.CaptureBullet;
                    var native = Bullet2Manager.Instance.FireBullet(source, GameDataBullets.Data, "test", new Vector3(), new Vector3(20, 0, 0),
                        Array.Empty<Collider>(), Array.Empty<Rigidbody>());
                    var first = host.World.Objects.Values.Single(r => r.Kind == WorldObjectKind.Bullet);
                    byte[] firstPayload = (byte[])first.Payload.Clone();
                    w._targets[first.Id - 1] = source;
                    Bullet2Manager.Created = w.CaptureBullet; var v = w.Accept(first); Assert(w.Apply(v), "first replica"); var b = (Bullet2)v.Native;
                    host._inputs.HostTime = w._inputs.HostTime = 100.5;
                    native.FlightTime = .37f; native.Position = new Vector3(10, 20, 30); native.Velocity = new Vector3(-20, 4, 2);
                    if (trigger == "ricochet") native.HasRicocheted = true;
                    if (trigger == "lifetime") native.Lifespan = .8f;
                    if (trigger == "impact") host.CaptureBulletImpact(native, native.Position, Quaternion.identity, "impact");
                    else host.UpdateBullets();
                    var changed = host.World.Objects[first.Id]; Assert(changed.Version == 2 && changed.CapturedAt == 100.5, "host did not recapture");
                    Assert(firstPayload.SequenceEqual(first.Payload), "shared mutable motion alias rewrote old payload");
                    w.Accept(changed); Assert(w.Apply(v) && ReferenceEquals(b, v.Native), "recapture application");
                    Equal(.37f, b.FlightTime, "captured age not applied");
                    w._inputs.HostTime = 100.6; w.StepBullet(b, .7f);
                    Equal(.37f + (float)(100.6 - 100.5), b.FlightTime, "recapture anchor stale");
                    Assert(b.IsActive && b.Velocity.x == -20, "recapture lifetime/motion lost");
                });
            }
            run("recaptured_shortened_lifetime_immediately_retires", w => {
                var v = w.New(Motion(.2f, 5)); Assert(w.Apply(v), "initial"); var b = (Bullet2)v.Native;
                w._inputs.HostTime = 100.4; w.Change(v, Motion(.7f, .6f), 100.4);
                Assert(w.Apply(v) && !b.IsActive && v.Native == null && Faults.Allocations == 1, "shortened lifespan ignored");
            });
            run("missing_source_defers_but_allocation_and_final_update_install_clock", w => {
                var p = Motion(.2f); p.Source = 7; var v = w.New(p);
                Assert(!w.Apply(v) && v.Application.Deferred, "missing source verified"); var b = (Bullet2)v.Native;
                w._inputs.HostTime = 100.1; w.StepBullet(b, .5f); Equal(.2f + (float)(100.1 - 100), b.FlightTime, "deferred allocation clock");
                p = Motion(.4f); p.Source = 7; w.Change(v, p, 100.1); Assert(!w.Apply(v), "source still missing");
                w._inputs.HostTime = 100.2; w.StepBullet(b, .5f); Equal(.4f + (float)(100.2 - 100.1), b.FlightTime, "deferred final-state clock");
                var target = w.AddSource(); Assert(w.Apply(v) && b.FiredFrom == target && Faults.Allocations == 1, "source repair");
            });
            run("spawn_failure_after_activation_retires_without_receipt", w => {
                Faults.ThrowAfterFire = true; var v = w.New(); w.ExpectThrow(() => w.Apply(v));
                var failed = Bullet2Manager.LastBullet;
                Assert(failed != null && !failed.IsActive && !failed.gameObject.activeInHierarchy && v.Native == null
                    && !w._bullets.ContainsKey(v.Record.Id) && !v.Application.IsVerified(1), "partial activation leaked or verified");
                Faults.ThrowAfterFire = false; Assert(w.Apply(v), "spawn retry");
                var b = (Bullet2)v.Native; w._inputs.HostTime = 100.1; w.StepBullet(b, .6f);
                Equal(.2f + (float)(100.1 - 100), b.FlightTime, "retry allocation clock");
            });
            run("partial_activation_refused_cleanup_retains_actual_failure_path_clock", w => {
                Faults.ThrowAfterFire = Faults.RefuseInactive = true; var v = w.New(Motion(.4f));
                w.ExpectThrow(() => w.Apply(v)); var b = Bullet2Manager.LastBullet;
                Assert(ReferenceEquals(v.Native, b) && w._bullets.ContainsKey(v.Record.Id) && !v.Application.IsVerified(1), "failure ownership lost");
                Faults.ThrowAfterFire = Faults.RefuseInactive = false;
                w._inputs.HostTime = 100.2; w.StepBullet(b, .8f);
                Equal(.4f + (float)(100.2 - 100), b.FlightTime, "failure cleanup anchor not assigned");
                Assert(b.IsActive && w.Apply(v) && Faults.Allocations == 1, "retained allocation did not recover");
            });
            run("post_allocation_activation_throw_keeps_allocation_clock", w => {
                Faults.ThrowActivationAt = 2; var v = w.New(Motion(.4f)); w.ExpectThrow(() => w.Apply(v)); var b = Bullet2Manager.LastBullet;
                Assert(ReferenceEquals(v.Native, b) && !v.Application.IsVerified(1), "allocation lost or falsely verified");
                Faults.ThrowActivationAt = 0; w._inputs.HostTime = 100.2; w.StepBullet(b, .8f);
                Equal(.4f + (float)(100.2 - 100), b.FlightTime, "allocation branch anchor missing");
                Assert(w.Apply(v) && Faults.Allocations == 1, "activation retry duplicated");
            });
            run("allocation_callback_return_null_cleans_partial_slot", w => {
                Faults.ReturnNullAfterFire = true; var v = w.New(); Assert(!w.Apply(v), "null spawn verified");
                Assert(Bullet2Manager.LastBullet != null && !Bullet2Manager.LastBullet.IsActive && v.Native == null && w._bullets.Count == 0,
                    "null return lost captured allocation");
            });
            run("failed_prediction_activation_keeps_adoption_clock", w => {
                var b = w.Predict(); var p = Motion(.4f); p.Source = 7; p.Request = 7; p.Epoch = 1;
                var v = w.New(p, owner: 1); Faults.ThrowActivationAt = Faults.Activations + 1;
                w.ExpectThrow(() => w.Apply(v)); Assert(ReferenceEquals(v.Native, b) && !v.Application.IsVerified(1), "adoption failure lost slot");
                Faults.ThrowActivationAt = 0; w._inputs.HostTime = 100.2; w.StepBullet(b, .8f);
                Equal(.4f + (float)(100.2 - 100), b.FlightTime, "pre-final adoption anchor missing");
                Assert(w.Apply(v) && Faults.Allocations == 1, "prediction retry duplicated");
            });
            Console.WriteLine("RESULT passed=" + passed + " failed=" + failed + " total=" + (passed + failed));
            return failed == 0 ? 0 : 1;
        }
        private static void ChangeAtCurrent(NativeWorldReplication w, View view, WorldMotionState state) => w.Change(view, state, w._inputs.HostTime);
    }
    internal sealed class FakeInputs { internal bool HasClock = true; internal double HostTime = 100; }
    internal sealed class FakeStates { internal void SendRecordReliably(WorldRecord record) { } }
    internal sealed class FakeGunPresentation
    {
        internal int Played;
        internal void PlaySource(WorldRecord record, WorldMotionState state, ulong peer, Func<ulong, WorldRecord> source,
            Func<WorldRecord, int, Gun2> gun, float now) { Played++; }
        internal void Update(float now) { }
    }
    internal sealed class WorldInput { internal uint Sequence, LoadoutEpoch; }
}

internal static class Faults
{
    internal static bool ThrowAfterFire, ReturnNullAfterFire, RefuseInactive;
    internal static int Allocations, Activations, EffectsPlayed, ThrowActivationAt, NextSlot;
    internal static void Reset()
    {
        ThrowAfterFire = ReturnNullAfterFire = RefuseInactive = false;
        Allocations = Activations = EffectsPlayed = ThrowActivationAt = NextSlot = 0;
        Bullet2Manager.Reuse = Bullet2Manager.LastBullet = null; Bullet2Manager.Created = null;
    }
}
namespace UnityEngine
{
    public class Object
    {
        public bool Destroyed;
        public static bool operator ==(Object a, Object b) => (ReferenceEquals(a, null) || a.Destroyed)
            ? ReferenceEquals(b, null) || b.Destroyed : ReferenceEquals(a, b);
        public static bool operator !=(Object a, Object b) => !(a == b);
        public override bool Equals(object other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
        public static GameObject Instantiate(GameObject prefab, Vector3 position, Quaternion rotation) => new GameObject();
        public static void Destroy(Object obj) { if (!ReferenceEquals(obj, null)) obj.Destroyed = true; }
    }
    public class GameObject : Object
    {
        public bool activeInHierarchy = true; public Transform transform;
        public GameObject() { transform = new Transform { gameObject = this }; }
        public T AddComponent<T>() where T : Component, new() => new T { gameObject = this };
        public void SetActive(bool active)
        {
            if (active && ++Faults.Activations == Faults.ThrowActivationAt) throw new InvalidOperationException("activation fault");
            activeInHierarchy = active;
        }
    }
    public class Component : Object { public GameObject gameObject; public Transform transform => gameObject.transform; }
    public class MonoBehaviour : Component { public bool enabled = true; }
    public class Collider : Component { }
    public class Rigidbody : Component { }
    public class Transform : Component { public Vector3 position; public Quaternion rotation = Quaternion.identity; }
    public class ParticleSystem : Component { public bool isPlaying; }
    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float a, float b, float c) { x = a; y = b; z = c; }
        public static Vector3 operator +(Vector3 a, Vector3 b) => new Vector3(a.x + b.x, a.y + b.y, a.z + b.z);
        public static Vector3 operator *(Vector3 a, float f) => new Vector3(a.x * f, a.y * f, a.z * f);
    }
    public struct Quaternion
    {
        public float x, y, z, w;
        public Quaternion(float a, float b, float c, float d) { x = a; y = b; z = c; w = d; }
        public static Quaternion identity => new Quaternion(0, 0, 0, 1);
    }
    public static class Physics { public static Vector3 gravity = new Vector3(0, -9.81f, 0); }
    public static class Time { public static float unscaledTime, fixedDeltaTime = .02f; }
}
namespace Falcon
{
    public static class GameDataBullets { public static BulletData Data; public static BulletData GetByName(string name) => Data; }
    public static class GameData { public static GameObject GetResource(string name) => null; }
}
namespace Falcon.Targeting { public class Target : Component { } }
namespace Falcon.Weapons
{
    public class BulletData { public string Name; public float Lifetime; }
    public class Gun2 { public Target OwnTarget; }
    public class Bullet2 : MonoBehaviour
    {
        public readonly int Slot = ++Faults.NextSlot;
        public BulletData Data; public Target FiredFrom; public Vector3 Position, Velocity;
        public float Gravity, FlightTime, Lifespan; public bool IsActive, HasRicocheted;
        public int InactiveCalls, TracerSteps;
        public void SetInactive() { InactiveCalls++; if (Faults.RefuseInactive) return; IsActive = false; gameObject.SetActive(false); }
        public void IncrementTracerPositions() { TracerSteps++; }
        public static (Vector3, Vector3) RunBulletMotion(Vector3 p, Vector3 v, float gravity, float elapsed)
        { v += new Vector3(0, gravity * Physics.gravity.y * elapsed, 0); return (p + v * elapsed, v); }
    }
    public class RingBuffer<T> { public T[] Data; public int Index; }
    public class Bullet2Manager : MonoBehaviour
    {
        public static Bullet2Manager Instance; public static Bullet2 Reuse, LastBullet;
        public static Action<Bullet2> Created;
        public bool IsInitialized = true;
        public Dictionary<string, RingBuffer<ParticleSystem>> SpawnedEffects = new Dictionary<string, RingBuffer<ParticleSystem>>();
        public Bullet2 FireBullet(Target source, BulletData data, string type, Vector3 p, Vector3 v, Collider[] colliders, Rigidbody[] bodies)
        {
            if (!IsInitialized) return null;
            Faults.Allocations++; var b = Reuse ?? new GameObject().AddComponent<Bullet2>(); Reuse = null; LastBullet = b;
            TCAMultiplayer.Sync.NativeWorldReplication.OnPoolAllocation(b);
            b.Data = data; b.FiredFrom = source; b.Position = p; b.Velocity = v;
            b.FlightTime = 0; b.Lifespan = data.Lifetime; b.Gravity = 1; b.HasRicocheted = false;
            b.IsActive = true; b.gameObject.SetActive(true);
            if (Faults.ThrowAfterFire) throw new InvalidOperationException("post-activation fire fault");
            Created?.Invoke(b);
            return Faults.ReturnNullAfterFire ? null : b;
        }
        public void SpawnEffect(string effect, Vector3 position, Quaternion rotation)
        {
            var pool = SpawnedEffects[effect]; var slot = pool.Data[pool.Index]; slot.isPlaying = true;
            slot.gameObject.SetActive(true); Faults.EffectsPlayed++;
        }
    }
}
namespace TCAMultiplayer.Game
{
    public class FloatingOriginService
    {
        public Vector3 AbsoluteToLocal(double x, double y, double z) => new Vector3((float)x, (float)y, (float)z);
        public void LocalToAbsolute(Vector3 p, out double x, out double y, out double z) { x = p.x; y = p.y; z = p.z; }
    }
}
namespace TCAMultiplayer.Core
{
    public enum GameState { InFlight, CatchingUp }
    public sealed class GameStateMachine { public GameState CurrentState; }
    public sealed class PlayerInfo { public uint LifeId = 1, LoadoutEpoch = 1; }
    public sealed class GameSession
    {
        public bool IsHost; public ulong LocalPeerId = 1; public PlayerInfo Player = new PlayerInfo();
        public GameStateMachine StateMachine = new GameStateMachine(); public PlayerInfo GetLocalPlayer() => Player;
    }
    public static class Log { public static void Warning(string category, string message) { } }
}
namespace TCAMultiplayer.Protocol
{
    public struct CampaignEntityStatePacket { public bool IsAlive; }
    public static class PacketSerializer { public static CampaignEntityStatePacket DeserializeCampaignEntityState(byte[] bytes)
        => new CampaignEntityStatePacket { IsAlive = bytes[0] != 0 }; }
    internal sealed class WorldActorState
    {
        internal bool Alive; internal uint LoadoutEpoch;
        internal static byte[] Encode(bool alive, uint epoch) => new byte[] { (byte)(alive ? 1 : 0), (byte)epoch };
        internal static WorldActorState Deserialize(byte[] bytes) => bytes == null || bytes.Length != 2 ? null
            : new WorldActorState { Alive = bytes[0] != 0, LoadoutEpoch = bytes[1] };
    }
}
#endif
