using System;
using System.Collections.Generic;
using System.Linq;
using Falcon;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using Falcon.Weapons;
using HarmonyLib;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Patches;
using TCAMultiplayer.Protocol;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private sealed class BulletBody
        {
            internal Bullet2 Native;
            internal GameObject Root;
            internal ulong Id;
            internal uint Life;
            internal WorldMotionState State;
            internal double BornAt;
            // Clock anchor for State on an accepted client replica. Prediction
            // birth/timeout still uses BornAt until a host record is adopted.
            internal double CapturedAt;
            internal double LastEventAt = double.NegativeInfinity;
            internal bool Ricochet;
            // Host-authoritative lag compensation state (never trusted from clients unbounded).
            internal ulong ShooterObjectId;
            internal double VisualRewindSeconds;
        }
        private struct RewoundAircraft
        {
            internal UniAircraft Aircraft;
            internal Vector3 SavedPosition;
            internal Quaternion SavedRotation;
        }
        private readonly Dictionary<Bullet2, BulletBody> _bulletOwners = new Dictionary<Bullet2, BulletBody>();
        private readonly Dictionary<ulong, BulletBody> _bullets = new Dictionary<ulong, BulletBody>();
        private readonly Dictionary<uint, BulletBody> _predictedBullets = new Dictionary<uint, BulletBody>();
        private readonly List<BulletBody> _bulletScratch = new List<BulletBody>(32);
        private readonly List<uint> _predictedBulletScratch = new List<uint>(16);
        private readonly List<RewoundAircraft> _rewoundScratch = new List<RewoundAircraft>(8);
        private BulletBody _capturingBullet;
        private Bullet2 _rewoundBullet;
        private bool _inLagCompStep;
        private readonly Dictionary<(ulong, uint, uint), WeaponCadence> _gunCadence = new Dictionary<(ulong, uint, uint), WeaponCadence>();
        private readonly GunPresentation _gunPresentation = new GunPresentation(
            (gun, barrel) => gun.OwnTarget != null && barrel.Barrel != null && barrel.FirePoint != null,
            (gun, barrel) => barrel.FireBarrel(gun.OwnTarget.Velocity),
            barrel => { if (HasBarrelSound(barrel)) barrel.StartLoopingFireSound(); },
            barrel => { if (HasBarrelSound(barrel)) barrel.StopLoopingFireSound(); },
            (operation, ex) => Core.Log.Warning("WORLD-COMBAT", $"Gun {operation} presentation disabled for this barrel: {ex.GetType().Name}: {ex.Message}"));
        private static readonly System.Reflection.FieldInfo BarrelSound = AccessTools.Field(typeof(Barrel2), "Sound");
        private bool _bulletEffectFailureReported;
        private WorldInput _currentShot;
        private uint _predictedShotSequence;
        private bool _materializingBullet;
        private static Action<Bullet2> _captureBulletAllocation;
        private Gun2 _capturingGun, _acceptedShotGun;
        private int _capturingGunIndex = -1, _capturingBarrelIndex = -1, _acceptedBarrelIndex = -1;
        private bool _gunCaptureFailureReported;
        private static readonly System.Reflection.MethodInfo NativeFireBullet = AccessTools.Method(typeof(Gun2), "FireBullet");
        private static readonly AccessTools.FieldRef<Gun2, int> ActiveGunBarrel = AccessTools.FieldRefAccess<Gun2, int>("ActiveBarrelIndex");
        private static readonly AccessTools.FieldRef<Bullet2Manager, bool> BulletManagerReady = AccessTools.FieldRefAccess<Bullet2Manager, bool>("IsInitialized");
        private static readonly AccessTools.FieldRef<Bullet2Manager, Dictionary<string, RingBuffer<ParticleSystem>>> BulletEffects =
            AccessTools.FieldRefAccess<Bullet2Manager, Dictionary<string, RingBuffer<ParticleSystem>>>("SpawnedEffects");
        private static readonly AccessTools.FieldRef<RingBuffer<ParticleSystem>, ParticleSystem[]> BulletEffectSlots =
            AccessTools.FieldRefAccess<RingBuffer<ParticleSystem>, ParticleSystem[]>("Data");
        private static readonly AccessTools.FieldRef<RingBuffer<ParticleSystem>, int> BulletEffectIndex =
            AccessTools.FieldRefAccess<RingBuffer<ParticleSystem>, int>("Index");

        [HarmonyPatch(typeof(Gun2), "FireFromNextBarrel")]
        private static class NativeGunBarrelCapture
        {
            [HarmonyPrefix]
            private static void Before(Gun2 __instance, out GunFiringContext.Frame __state)
            {
                bool sequential = __instance?.GunData?.Gun?.UseSequentialFiring ?? false;
                __state = GunFiringContext.Begin(__instance, sequential ? ActiveGunBarrel(__instance) : 0, sequential);
            }

            [HarmonyFinalizer]
            private static void After(GunFiringContext.Frame __state) => GunFiringContext.End(__state);
        }

        // The pool selects its slot before Bullet2.FireBullet can fail. Retain
        // that exact handle so a partial activation cannot escape failed creation.
        [HarmonyPatch(typeof(Bullet2), "FireBullet")]
        private static class NativeBulletAllocationCapture
        {
            [HarmonyPrefix]
            private static void Before(Bullet2 __instance) => _captureBulletAllocation?.Invoke(__instance);
        }

        private void InitializeBullets()
        {
            WorldCombatPatch.GunShot = RequestGunShot;
            WorldCombatPatch.GunShotFinished = FinishGunShot;
            WorldCombatPatch.BulletCreated = CaptureBullet;
            WorldCombatPatch.BulletStep = StepBullet;
            WorldCombatPatch.BulletStepFinished = FinishStepBullet;
            WorldCombatPatch.BulletImpact = CaptureBulletImpact;
        }

        private void ResetBullets()
        {
            if (_rewoundScratch != null && _rewoundScratch.Count > 0)
                RestoreRewoundAircraft();
            _inLagCompStep = false;
            _rewoundBullet = null;
            _capturingBullet = null;
            _gunPresentation.Reset();
            foreach (var pair in _bulletOwners)
            {
                if (pair.Key != null) pair.Key.SetInactive();
                else if (pair.Value.Root != null) pair.Value.Root.SetActive(false);
            }
            _bulletOwners.Clear(); _bullets.Clear(); _predictedBullets.Clear(); _gunCadence.Clear();
            _bulletEffectFailureReported = false;
            _gunCaptureFailureReported = false;
            FinishGunShot();
            _acceptedShotGun = null; _acceptedBarrelIndex = -1;
        }

        private void DisposeBullets()
        {
            if (_rewoundScratch != null && _rewoundScratch.Count > 0)
                RestoreRewoundAircraft();
            WorldCombatPatch.GunShot = null; WorldCombatPatch.GunShotFinished = null;
            WorldCombatPatch.BulletCreated = null; WorldCombatPatch.BulletStep = null; WorldCombatPatch.BulletStepFinished = null; WorldCombatPatch.BulletImpact = null;
            _gunPresentation.Reset();
        }

        private bool RequestGunShot(Gun2 gun, Vector3 position, Vector3 forward)
        {
            FinishGunShot();
            if (!Active) return true;
            if (IsLocalNativeInputBlocked(gun?.OwnTarget)) return false;
            CaptureGunPresentation(gun, position, forward);
            if (_session.IsHost) return true;
            if (_localAircraft() == null || gun.OwnTarget != _localAircraft().Target || !_inputs.HasClock || RearmPending || !gun.HasAmmo()) return false;
            float visualLag = _remotes?.EstimateVisualLagForAim(position, forward, _inputs.HostTime) ?? 0f;
            var shot = new WorldMotionState { Vx = forward.x, Vy = forward.y, Vz = forward.z, Lifetime = 1,
                Age = visualLag, GunIndex = 0, BarrelIndex = _capturingBarrelIndex };
            _origin.LocalToAbsolute(position, out shot.X, out shot.Y, out shot.Z);
            _predictedShotSequence = _inputs.Submit(WorldInputKind.GunShot, shot.Serialize());
            return _predictedShotSequence != 0;
        }

        private void AcceptGunShot(ulong peer, WorldInput input)
        {
            var shot = WorldMotionState.Deserialize(input.Payload);
            var aircraft = GetPlayerAircraft(peer);
            var gun = aircraft?.FireControl?.Gun;
            if (shot == null || aircraft == null || aircraft.Target == null || gun?.Barrels == null || gun.Barrels.Count == 0)
            { _inputs.Reject(peer, input, WorldInputRejection.NotReady); return; }
            var position = _origin.AbsoluteToLocal(shot.X, shot.Y, shot.Z);
            var direction = new Vector3(shot.Vx, shot.Vy, shot.Vz);
            double hostNow = _inputs.HostTime;
            double lagSeconds = Math.Max(0, hostNow - input.HostTime);
            float allowedDistance = 25 + aircraft.Target.Velocity.magnitude * (float)(.25 + lagSeconds);
            float allowedAngle = Math.Min(65f, 20f + 160f * (float)lagSeconds);
            bool validBarrel = (shot.GunIndex == -1 || shot.GunIndex == 0)
                && gun.Barrels.Where((b, i) => shot.BarrelIndex == -1 || shot.BarrelIndex == i)
                    .Any(b => b != null && b.FirePoint != null
                        && (b.FirePoint.position - position).sqrMagnitude < allowedDistance * allowedDistance
                        && Vector3.Angle(b.FirePoint.forward, direction) < allowedAngle);
            ulong shooterObjId = 0;
            _playerObjects.TryGetValue(peer, out shooterObjId);
            if (!validBarrel && (shot.GunIndex == -1 || shot.GunIndex == 0)
                && shooterObjId != 0 && World.Objects.TryGetValue(shooterObjId, out var shooterRecord))
            {
                // High-G tracking turns at 150-250 ms ping can outrun the host's
                // interpolated clone rotation; also validate against the shooter's latest
                // accepted canonical pose (which has zero host-side interpolation delay).
                var canonicalActor = ReadCachedActor(shooterRecord);
                if (canonicalActor != null && canonicalActor.Alive)
                {
                    var canonPos = _origin.AbsoluteToLocal(canonicalActor.Motion.PosX, canonicalActor.Motion.PosY, canonicalActor.Motion.PosZ);
                    var canonRot = new Quaternion(canonicalActor.Motion.RotX, canonicalActor.Motion.RotY, canonicalActor.Motion.RotZ, canonicalActor.Motion.RotW);
                    var canonFwd = canonRot * Vector3.forward;
                    float canonDist = allowedDistance + 8f;
                    if ((canonPos - position).sqrMagnitude < canonDist * canonDist
                        && Vector3.Angle(canonFwd, direction) < allowedAngle)
                        validBarrel = true;
                }
            }
            if (!validBarrel || direction.sqrMagnitude < .9f || direction.sqrMagnitude > 1.1f)
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            if (!gun.HasAmmo()) { _inputs.Reject(peer, input, WorldInputRejection.NoAmmo); return; }
            var key = (peer, input.Life, input.LoadoutEpoch);
            if (!_gunCadence.TryGetValue(key, out var cadence)) _gunCadence[key] = cadence = new WeaponCadence();
            int simultaneous = gun.GunData.Gun.UseSequentialFiring ? 1 : gun.Barrels.Count;
            if (!cadence.TryTake(input.HostTime, hostNow, Math.Max(.001, gun.GunData.Gun.FireDelay), simultaneous))
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            // Keep native collision exclusions for this aircraft; never install the old ignore-all-damageables safety list.
            foreach (var collider in aircraft.GetComponentsInChildren<Collider>(true)) gun.AddIgnoredCollider(collider);
            gun.AddIgnoredRigidbody(aircraft.Rigidbody);
            _currentShot = input;
            _acceptedShotGun = gun;
            _acceptedBarrelIndex = shot.BarrelIndex >= 0 ? shot.BarrelIndex : FindBarrelAtPose(gun, position, direction);
            int firedBarrel = _acceptedBarrelIndex;
            _capturingBullet = null;
            bool fired;
            BulletBody createdBody = null;
            try
            {
                fired = (bool)NativeFireBullet.Invoke(gun, new object[] { position, direction.normalized });
                createdBody = _capturingBullet;
            }
            catch (Exception ex)
            {
                Core.Log.Warning("WORLD-COMBAT", "Gun shot failed: " + ex.Message);
                _inputs.Reject(peer, input, WorldInputRejection.NativeFailure);
                return;
            }
            finally { _currentShot = null; _acceptedShotGun = null; _acceptedBarrelIndex = -1; _capturingBullet = null; }
            if (!fired)
            {
                _inputs.Reject(peer, input, WorldInputRejection.NativeFailure);
                return;
            }
            PlayGunPresentation(gun, firedBarrel);
            if (peer != _session.LocalPeerId && createdBody != null && createdBody.Native != null && createdBody.Native.IsActive)
                ApplyHostBulletLagCompensation(peer, input, shot, shooterObjId, aircraft, createdBody, hostNow);
        }

        private void ApplyHostBulletLagCompensation(
            ulong peer,
            WorldInput input,
            WorldMotionState shot,
            ulong shooterObjId,
            UniAircraft shooterAircraft,
            BulletBody body,
            double hostNow)
        {
            float peerRttMs = _connection.GetPeerSmoothedRttMs(peer);
            AircraftPoseHistory.ComputeBoundedRewind(hostNow, input.HostTime, shot.Age, peerRttMs,
                out double wireLag, out double visualRewind);
            body.ShooterObjectId = shooterObjId;
            body.VisualRewindSeconds = visualRewind;
            body.BornAt = Math.Max(0.0, hostNow - wireLag);

            if (wireLag <= 0.001 && visualRewind <= 0.001) return;

            // Align inherited shooter velocity with the shooter's velocity at T_shot during hard turns.
            if (wireLag > 0.015 && shooterObjId != 0 && _poseHistory != null
                && _poseHistory.TrySample(shooterObjId, input.Life, input.HostTime, out var shooterHist))
            {
                var histVel = new Vector3(shooterHist.VelX, shooterHist.VelY, shooterHist.VelZ);
                var deltaVel = histVel - shooterAircraft.Target.Velocity;
                if (deltaVel.sqrMagnitude < 80f * 80f)
                    body.Native.Velocity += deltaVel;
            }

            if (wireLag <= 0.001) return;

            double fixedDt = Math.Max(0.005, Time.fixedDeltaTime);
            double simTime = hostNow - wireLag;
            double remaining = wireLag;
            int steps = 0;
            while (remaining > 0.0005 && steps < 20 && body.Native != null && body.Native.IsActive)
            {
                double dt = Math.Min(fixedDt, remaining);
                double targetTime = Math.Max(hostNow - AircraftPoseHistory.MaxTotalRewindSeconds, simTime - visualRewind);
                StepHostBulletWithRewind(body, (float)dt, targetTime);
                simTime += dt;
                remaining -= dt;
                steps++;
            }

            // Publish caught-up bullet position/age so remote tracers match the shooter's prediction with zero snap-back.
            if (body.Native != null && body.Native.IsActive && body.Id != 0 && World.Objects.ContainsKey(body.Id))
            {
                CaptureBulletMotion(body);
                World.Update(body.Id, body.State.Serialize());
            }
        }

        private void StepHostBulletWithRewind(BulletBody body, float dt, double targetHostTime)
        {
            var bullet = body.Native;
            if (bullet == null || !bullet.IsActive) return;
            _inLagCompStep = true;
            try
            {
                RewindNearbyAircraftForBullet(bullet, body.ShooterObjectId, dt, targetHostTime);
                bullet.UpdateBullet(dt);
            }
            finally
            {
                RestoreRewoundAircraft();
                _inLagCompStep = false;
            }
        }

        private void RewindNearbyAircraftForBullet(Bullet2 bullet, ulong shooterObjId, float dt, double targetHostTime)
        {
            RestoreRewoundAircraft();
            if (_poseHistory == null || _poseHistory.TrackCount == 0 || bullet == null || !bullet.IsActive) return;

            Vector3 segA = bullet.transform.position;
            Vector3 segB = segA + bullet.Velocity * (Math.Max(0.001f, dt) * 1.15f);
            double broadphaseR2 = AircraftPoseHistory.BroadphaseRadiusMeters * AircraftPoseHistory.BroadphaseRadiusMeters;

            // Check player aircraft (Host local + remote players).
            foreach (var pair in _playerObjects)
            {
                ulong objId = pair.Value;
                if (objId == 0 || objId == shooterObjId) continue;
                var ac = GetPlayerAircraft(pair.Key);
                if (ac == null || ac.Damage?.IsDestroyed == true || !ac.gameObject.activeInHierarchy) continue;
                if (!World.Objects.TryGetValue(objId, out var rec)) continue;
                TryRewindCandidateAircraft(ac, objId, rec.Life, targetHostTime, segA, segB, broadphaseR2);
            }

            // Check living Campaign AI aircraft.
            foreach (var objId in _campaignObjects.Values)
            {
                if (objId == 0 || objId == shooterObjId) continue;
                if (!World.Objects.TryGetValue(objId, out var rec) || rec.Kind != WorldObjectKind.CampaignAircraft) continue;
                var tgt = ResolveTarget(objId);
                var ac = tgt != null ? tgt.GetComponentInParent<UniAircraft>() : null;
                if (ac == null || ac.Damage?.IsDestroyed == true || !ac.gameObject.activeInHierarchy) continue;
                TryRewindCandidateAircraft(ac, objId, rec.Life, targetHostTime, segA, segB, broadphaseR2);
            }

            if (_rewoundScratch.Count > 0)
                Physics.SyncTransforms();
        }

        private void TryRewindCandidateAircraft(
            UniAircraft ac, ulong objId, uint life, double targetHostTime,
            Vector3 segA, Vector3 segB, double broadphaseR2)
        {
            if (!_poseHistory.TrySample(objId, life, targetHostTime, out var hist)) return;
            Vector3 curPos = ac.transform.position;
            Vector3 histPos = _origin.AbsoluteToLocal(hist.PosX, hist.PosY, hist.PosZ);

            // Rewind ONLY if either the current or rewound position is near this bullet's 1-tick ray segment.
            double curDistSq = AircraftPoseHistory.DistanceSquaredPointToSegment(
                curPos.x, curPos.y, curPos.z, segA.x, segA.y, segA.z, segB.x, segB.y, segB.z);
            double histDistSq = AircraftPoseHistory.DistanceSquaredPointToSegment(
                histPos.x, histPos.y, histPos.z, segA.x, segA.y, segA.z, segB.x, segB.y, segB.z);
            if (curDistSq > broadphaseR2 && histDistSq > broadphaseR2) return;

            _rewoundScratch.Add(new RewoundAircraft
            {
                Aircraft = ac,
                SavedPosition = curPos,
                SavedRotation = ac.transform.rotation
            });
            ac.transform.SetPositionAndRotation(histPos, new Quaternion(hist.RotX, hist.RotY, hist.RotZ, hist.RotW));
        }

        private void RestoreRewoundAircraft()
        {
            if (_rewoundScratch == null || _rewoundScratch.Count == 0) return;
            for (int i = _rewoundScratch.Count - 1; i >= 0; i--)
            {
                var entry = _rewoundScratch[i];
                if (entry.Aircraft != null)
                    entry.Aircraft.transform.SetPositionAndRotation(entry.SavedPosition, entry.SavedRotation);
            }
            _rewoundScratch.Clear();
            Physics.SyncTransforms();
        }

        private void RecordAircraftPoseHistory()
        {
            double hostNow = _inputs.HostTime;
            foreach (var pair in _playerObjects)
            {
                ulong objId = pair.Value;
                if (objId == 0 || !World.Objects.TryGetValue(objId, out var rec)) continue;
                var ac = GetPlayerAircraft(pair.Key);
                if (ac == null || ac.Damage?.IsDestroyed == true || !ac.gameObject.activeInHierarchy) continue;
                RecordOneAircraftPose(objId, rec.Life, hostNow, ac);
            }
            foreach (var objId in _campaignObjects.Values)
            {
                if (objId == 0 || !World.Objects.TryGetValue(objId, out var rec) || rec.Kind != WorldObjectKind.CampaignAircraft) continue;
                var tgt = ResolveTarget(objId);
                var ac = tgt != null ? tgt.GetComponentInParent<UniAircraft>() : null;
                if (ac == null || ac.Damage?.IsDestroyed == true || !ac.gameObject.activeInHierarchy) continue;
                RecordOneAircraftPose(objId, rec.Life, hostNow, ac);
            }
        }

        private void RecordOneAircraftPose(ulong objId, uint life, double hostNow, UniAircraft ac)
        {
            Transform tf = ac.transform;
            _origin.LocalToAbsolute(tf.position, out double ax, out double ay, out double az);
            Quaternion rot = tf.rotation;
            Vector3 vel = ac.Target != null ? ac.Target.Velocity : (ac.Rigidbody != null ? ac.Rigidbody.velocity : Vector3.zero);
            _poseHistory?.Record(objId, life, hostNow, ax, ay, az, rot.x, rot.y, rot.z, rot.w, vel.x, vel.y, vel.z);
        }

        private void FinishGunShot()
        {
            _predictedShotSequence = 0;
            _capturingGun = null;
            _capturingGunIndex = _capturingBarrelIndex = -1;
        }

        private void CaptureGunPresentation(Gun2 gun, Vector3 position, Vector3 forward)
        {
            // These are cosmetic indices captured before native deviation/aim
            // assist, while Gun2 still identifies the actual emitting barrel.
            // An unavailable presentation dependency must not veto a real shot.
            try
            {
                _capturingGun = gun;
                _capturingBarrelIndex = ReferenceEquals(gun, _acceptedShotGun) ? _acceptedBarrelIndex : GunFiringContext.Take(gun);
                if (_capturingBarrelIndex < 0) _capturingBarrelIndex = FindBarrelAtPose(gun, position, forward);
                _capturingGunIndex = FindSourceGunIndex(gun);
            }
            catch (Exception ex)
            {
                _capturingGunIndex = _capturingBarrelIndex = -1;
                if (_gunCaptureFailureReported) return;
                _gunCaptureFailureReported = true;
                try { Core.Log.Warning("WORLD-COMBAT", "Gun presentation capture failed: " + ex.GetType().Name + ": " + ex.Message); }
                catch (Exception) { /* Optional capture diagnostics cannot veto the shot. */ }
            }
        }

        private static int FindBarrelAtPose(Gun2 gun, Vector3 position, Vector3 forward)
        {
            int found = -1;
            if (gun?.Barrels == null) return found;
            for (int i = 0; i < gun.Barrels.Count; i++)
            {
                var point = gun.Barrels[i]?.FirePoint;
                if (point == null || (point.position - position).sqrMagnitude > .0001f || Vector3.Angle(point.forward, forward) > .1f) continue;
                // Direct third-party FireBullet calls can have coincident
                // muzzles. Unknown is safer than presenting the wrong barrel.
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        private static int FindSourceGunIndex(Gun2 gun)
        {
            var target = gun?.OwnTarget;
            if (target == null) return -1;
            var aircraft = target.GetComponentInParent<UniAircraft>();
            if (aircraft != null) return ReferenceEquals(aircraft.FireControl?.Gun, gun) ? 0 : -1;
            var vehicle = target.GetComponentInParent<JVehicle2>();
            if (vehicle?.Turrets != null)
                for (int i = 0; i < vehicle.Turrets.Count; i++)
                    if (ReferenceEquals(vehicle.Turrets[i]?.Gun, gun)) return i;
            return -1;
        }

        private Gun2 ResolveSourceGun(WorldRecord source, int gunIndex)
        {
            var target = ResolveTarget(source.Id);
            if (target == null || gunIndex < 0) return null;
            if (source.Kind == WorldObjectKind.Vehicle)
            {
                var vehicle = target.GetComponentInParent<JVehicle2>();
                return vehicle != null && vehicle.Turrets != null && gunIndex < vehicle.Turrets.Count
                    ? vehicle.Turrets[gunIndex]?.Gun : null;
            }
            return gunIndex == 0 ? target.GetComponentInParent<UniAircraft>()?.FireControl?.Gun : null;
        }

        private void CaptureBullet(Bullet2 bullet)
        {
            if (!Active || bullet == null || !bullet.IsActive || _materializingBullet) return;
            ReleaseReusedBullet(bullet);
            ulong sourceId = ResolveTargetId(bullet.FiredFrom);
            World.Objects.TryGetValue(sourceId, out var source);
            var body = new BulletBody { Native = bullet, Root = bullet.gameObject, BornAt = _inputs.HostTime,
                Life = source?.Life ?? 0,
                State = new WorldMotionState { Source = sourceId,
                    Request = _session.IsHost ? _currentShot?.Sequence ?? 0 : _predictedShotSequence,
                    Epoch = _session.IsHost ? _currentShot?.LoadoutEpoch ?? 0 : _session.GetLocalPlayer()?.LoadoutEpoch ?? 0 } };
            if (_capturingGun != null && ReferenceEquals(_capturingGun.OwnTarget, bullet.FiredFrom))
            {
                body.State.GunIndex = _capturingGunIndex;
                body.State.BarrelIndex = _capturingBarrelIndex;
            }
            CaptureBulletMotion(body);
            if (_session.IsHost)
            {
                var record = World.Create(WorldObjectKind.Bullet, source?.Owner ?? 0, source?.Life ?? 0, bullet.Data.Name, body.State.Serialize());
                body.Id = record.Id; _bullets[record.Id] = body;
                if (_currentShot != null) _capturingBullet = body;
            }
            else if (_predictedShotSequence != 0) _predictedBullets[_predictedShotSequence] = body;
            _bulletOwners[bullet] = body;
        }

        private void ReleaseReusedBullet(Bullet2 bullet)
        {
            if (!_bulletOwners.TryGetValue(bullet, out var previous)) return;
            _bulletOwners.Remove(bullet);
            if (previous.Id != 0)
            {
                _bullets.Remove(previous.Id);
                if (_session.IsHost) World.Remove(Scope, previous.Id);
                else if (_views.TryGetValue(previous.Id, out var view)) view.Native = null;
            }
            else if (previous.State.Request != 0) _predictedBullets.Remove(previous.State.Request);
        }

        private void CaptureBulletMotion(BulletBody body)
        {
            var bullet = body.Native; var p = body.State;
            _origin.LocalToAbsolute(bullet.Position, out p.X, out p.Y, out p.Z);
            p.Vx = bullet.Velocity.x; p.Vy = bullet.Velocity.y; p.Vz = bullet.Velocity.z;
            p.Age = bullet.FlightTime; p.Lifetime = bullet.Lifespan; p.Gravity = bullet.Gravity;
            var q = bullet.transform.rotation; p.Qx = q.x; p.Qy = q.y; p.Qz = q.z; p.Qw = q.w;
            body.Ricochet = bullet.HasRicocheted;
        }

        private bool StepBullet(Bullet2 bullet, float dt)
        {
            if (!Active) return true;
            if (_session.IsHost)
            {
                if (!_inLagCompStep && bullet != null && bullet.IsActive
                    && _bulletOwners.TryGetValue(bullet, out var hostBody)
                    && hostBody.VisualRewindSeconds > 0.001)
                {
                    double hostNow = _inputs.HostTime;
                    double targetTime = Math.Max(hostNow - AircraftPoseHistory.MaxTotalRewindSeconds, hostNow - hostBody.VisualRewindSeconds);
                    RewindNearbyAircraftForBullet(bullet, hostBody.ShooterObjectId, dt, targetTime);
                    if (_rewoundScratch.Count > 0) _rewoundBullet = bullet;
                }
                return true;
            }
            if (!bullet.IsActive) return false;
            // A separate accumulated local age can reach the lifespan before
            // the shared audit's monotonic host clock. That made a normally
            // expired, correctly owned slot look missing and recreated it.
            // Use the same accepted-state clock in both paths; unconfirmed
            // prediction and untracked native presentation retain native dt.
            if (_inputs.HasClock && _bulletOwners.TryGetValue(bullet, out var body)
                && body.Id != 0 && body.State != null && ReferenceEquals(body.Native, bullet)
                && _bullets.TryGetValue(body.Id, out var current) && ReferenceEquals(current, body))
                bullet.FlightTime = BulletAge(body.State, body.CapturedAt, _inputs.HostTime);
            else bullet.FlightTime += dt;
            if (bullet.FlightTime >= bullet.Lifespan) { bullet.SetInactive(); return false; }
            (bullet.Position, bullet.Velocity) = Bullet2.RunBulletMotion(bullet.Position, bullet.Velocity, bullet.Gravity, dt);
            bullet.transform.position = bullet.Position;
            bullet.IncrementTracerPositions();
            return false;
        }

        private void FinishStepBullet(Bullet2 bullet)
        {
            if (_rewoundBullet != null && ReferenceEquals(bullet, _rewoundBullet))
            {
                _rewoundBullet = null;
                RestoreRewoundAircraft();
            }
        }

        private static float BulletAge(WorldMotionState state, double capturedAt, double hostTime)
            => state.Age + (float)Math.Max(0, hostTime - capturedAt);

        private void CaptureBulletImpact(Bullet2 bullet, Vector3 position, Quaternion rotation, string effect)
        {
            if (!Active || !_session.IsHost || !_bulletOwners.TryGetValue(bullet, out var body) || body.Id == 0) return;
            CaptureBulletMotion(body);
            var p = body.State;
            _origin.LocalToAbsolute(position, out p.X, out p.Y, out p.Z);
            p.Qx = rotation.x; p.Qy = rotation.y; p.Qz = rotation.z; p.Qw = rotation.w;
            p.Effect = effect ?? ""; p.Event++;
            body.LastEventAt = _inputs.HostTime;
            World.Update(body.Id, p.Serialize());
        }

        private bool ApplyBullet(View view)
        {
            var record = view.Record;
            var p = WorldMotionState.Deserialize(record.Payload);
            if (p == null) return false;
            if (!_inputs.HasClock)
            {
                if (p.Terminal != 0 && !RetireBulletView(view)) return false;
                return DeferNativeApplication(view);
            }
            var position = _origin.AbsoluteToLocal(p.X, p.Y, p.Z);
            bool hadBody = view.Native is Bullet2 live && live != null && live.IsActive && view.AppliedVersion != 0;
            if (record.Owner == _session.LocalPeerId && p.Request != 0
                && _predictedBullets.TryGetValue(p.Request, out var prediction)
                && prediction.Life == record.Life && prediction.State.Epoch == p.Epoch)
            {
                if (!ReferenceEquals(prediction.Native, null) && _bulletOwners.TryGetValue(prediction.Native, out var owned) && ReferenceEquals(owned, prediction))
                {
                    if (prediction.Native != null)
                    {
                        if (view.Native == null && AmmoBeltPredictionMatches(prediction.Native, record.Archetype))
                        {
                            view.Native = prediction.Native; prediction.Id = record.Id;
                            prediction.State = p; prediction.CapturedAt = record.CapturedAt;
                            _bullets[record.Id] = prediction;
                        }
                        else RejectPredictedBullet(p.Request);
                    }
                    else
                    {
                        if (prediction.Root != null) prediction.Root.SetActive(false);
                        _bulletOwners.Remove(prediction.Native);
                    }
                }
                _predictedBullets.Remove(p.Request);
            }
            double hostTime = _inputs.HostTime;
            float elapsed = (float)Math.Max(0, hostTime - record.CapturedAt);
            float age = BulletAge(p, record.CapturedAt, hostTime);
            if (p.Terminal != 0 || age >= p.Lifetime)
            {
                // A timed fuze explodes at expiry and a close-range / lag-compensated impact
                // can terminate on its birth frame; its reliable Terminal=1 update can coalesce
                // or overtake the unreliable Terminal=0 event. Play fresh impact/burst VFX even
                // when Terminal=1 is the first version received, while ignoring stale late-join records.
                bool freshTerminalImpact = p.Terminal != 0 && p.Event != 0
                    && !string.IsNullOrEmpty(p.Effect) && (hostTime - record.CapturedAt) < 0.75;
                bool presentedEvent = freshTerminalImpact || (view.AppliedVersion != 0 && (p.Terminal != 0 || p.Age >= p.Lifetime));
                if (!RetireBulletView(view)) return false;
                return ApplyTransientEffect(view, p, presentedEvent, true);
            }
            if (Bullet2Manager.Instance == null || !BulletManagerReady(Bullet2Manager.Instance)) return DeferNativeApplication(view);
            if (view.Native == null && _bullets.TryGetValue(record.Id, out var tracked))
            {
                MarkNativeMismatch(view);
                if (tracked.Native != null) view.Native = tracked.Native;
                else if (!RetireBulletView(view)) return false;
            }
            if (view.Native is Bullet2 existing && (existing == null || !existing.IsActive
                || !_bulletOwners.TryGetValue(existing, out var ownership) || ownership.Id != record.Id))
            { MarkNativeMismatch(view); if (!RetireBulletView(view)) return false; }
            var data = GameDataBullets.GetByName(record.Archetype);
            if (data == null) return false;
            if (view.Native != null && (!(view.Native is Bullet2 typed) || !ReferenceEquals(typed.Data, data)))
            { MarkNativeMismatch(view); if (!RetireBulletView(view)) return false; }
            bool sourceReady = ResolveTransientTarget(p.Source, out var source);
            var velocity = new Vector3(p.Vx, p.Vy, p.Vz);
            AdvanceBallistic(ref position, ref velocity, p.Gravity, elapsed);
            var bullet = view.Native as Bullet2;
            bool newborn = bullet == null;
            if (newborn)
            {
                MarkNativeMismatch(view);
                _materializingBullet = true;
                Bullet2 allocation = null;
                var previousCapture = _captureBulletAllocation;
                try
                {
                    _captureBulletAllocation = allocated => { allocation = allocated; ReleaseReusedBullet(allocated); };
                    bullet = Bullet2Manager.Instance.FireBullet(source, data, record.Archetype, position, velocity,
                        Array.Empty<Collider>(), Array.Empty<Rigidbody>());
                    if (bullet == null) return false;
                    allocation = bullet;
                    ReleaseReusedBullet(bullet);
                    _bullets[record.Id] = _bulletOwners[bullet] = new BulletBody { Native = bullet, Root = bullet.gameObject, Id = record.Id, State = p, Life = record.Life, CapturedAt = record.CapturedAt };
                    view.Native = bullet;
                    allocation = null;
                }
                finally
                {
                    _captureBulletAllocation = previousCapture;
                    _materializingBullet = false;
                    if (allocation != null)
                    {
                        // Retain ownership if even failure cleanup throws. The
                        // next bounded attempt can retire this same slot safely.
                        view.Native = allocation;
                        _bullets[record.Id] = _bulletOwners[allocation] = new BulletBody
                            { Native = allocation, Root = allocation.gameObject, Id = record.Id, State = p, Life = record.Life, CapturedAt = record.CapturedAt };
                        RetireBulletView(view);
                    }
                }
            }
            bool validMotion = FiniteTransient(bullet.Position) && FiniteTransient(bullet.Velocity)
                && FiniteTransient(bullet.FlightTime) && bullet.FlightTime >= 0 && bullet.FlightTime < p.Lifetime;
            bool matches = bullet.IsActive && bullet.gameObject.activeInHierarchy && bullet.enabled
                && ReferenceEquals(bullet.Data, data) && bullet.FiredFrom == source
                && bullet.Gravity == p.Gravity && bullet.Lifespan == p.Lifetime && validMotion;
            if (!matches) MarkNativeMismatch(view);
            bullet.enabled = true; bullet.gameObject.SetActive(true);
            bullet.FiredFrom = source; bullet.Gravity = p.Gravity; bullet.Lifespan = p.Lifetime;
            if (newborn || !validMotion || view.AppliedVersion != record.Version)
            {
                bullet.Position = position; bullet.Velocity = velocity; bullet.FlightTime = age;
                bullet.transform.position = position;
            }
            if (!bullet.IsActive || !bullet.gameObject.activeInHierarchy || !bullet.enabled || !ReferenceEquals(bullet.Data, data)
                || bullet.FiredFrom != source || bullet.Gravity != p.Gravity || bullet.Lifespan != p.Lifetime
                || !FiniteTransient(bullet.Position) || !FiniteTransient(bullet.Velocity)
                || !FiniteTransient(bullet.FlightTime) || bullet.FlightTime < 0 || bullet.FlightTime >= p.Lifetime
                || !_bulletOwners.TryGetValue(bullet, out var finalOwner) || finalOwner.Id != record.Id) return false;
            finalOwner.State = p;
            finalOwner.CapturedAt = record.CapturedAt;
            if (!sourceReady) return DeferNativeApplication(view);
            if (!ApplyTransientEffect(view, p, hadBody && !newborn, true)) return false;
            bool firstApplication = view.AppliedVersion == 0;
            view.AppliedVersion = record.Version;
            bool currentEpoch = p.Epoch == 0 || (World.Objects.TryGetValue(p.Source, out var sourceRecord)
                && (sourceRecord.Kind != WorldObjectKind.Aircraft
                    || WorldActorState.Deserialize(sourceRecord.Payload)?.LoadoutEpoch == p.Epoch));
            if (firstApplication && age < .5f && currentEpoch)
                _gunPresentation.PlaySource(record, p, _session.LocalPeerId,
                    id => World.Objects.TryGetValue(id, out var source) ? source : null, ResolveSourceGun, Time.unscaledTime);
            return true;
        }

        private static void AdvanceBallistic(ref Vector3 position, ref Vector3 velocity, float gravity, float elapsed)
        {
            float step = Time.fixedDeltaTime;
            int ticks = (int)(elapsed / step);
            // Closed form of native semi-implicit Euler; no unbounded catch-up loop.
            Vector3 acceleration = new Vector3(0, gravity * Physics.gravity.y, 0);
            position += velocity * (ticks * step) + acceleration * (step * step * ticks * (ticks + 1) * .5f);
            velocity += acceleration * (ticks * step);
            float remainder = elapsed - ticks * step;
            if (remainder > 0) (position, velocity) = Bullet2.RunBulletMotion(position, velocity, gravity, remainder);
        }

        private static bool TryPlayBulletEffect(WorldMotionState state, Vector3 position)
        {
            var manager = Bullet2Manager.Instance;
            if (manager == null || !BulletManagerReady(manager)) return false;
            var pools = BulletEffects(manager);
            if (pools == null || !pools.TryGetValue(state.Effect, out var pool) || pool == null) return false;
            var slots = BulletEffectSlots(pool); int index = BulletEffectIndex(pool);
            if (slots == null || index < 0 || index >= slots.Length || slots[index] == null) return false;
            var effect = slots[index];
            try { manager.SpawnEffect(state.Effect, position, new Quaternion(state.Qx, state.Qy, state.Qz, state.Qw)); }
            catch (Exception)
            {
                // A failure after activation must not schedule a second impact.
                if (effect != null && effect.gameObject.activeInHierarchy && effect.isPlaying) return true;
                throw;
            }
            return effect != null && effect.gameObject.activeInHierarchy && effect.isPlaying;
        }

        private bool RetireBulletView(View view)
        {
            if (_bullets.TryGetValue(view.Record.Id, out var body))
            {
                var bullet = body.Native;
                if (!ReferenceEquals(bullet, null) && _bulletOwners.TryGetValue(bullet, out var owner) && ReferenceEquals(owner, body))
                {
                    if (bullet != null)
                    {
                        bullet.SetInactive();
                        if (bullet.IsActive || bullet.gameObject.activeInHierarchy) return false;
                    }
                    else if (body.Root != null)
                    {
                        body.Root.SetActive(false);
                        if (body.Root.activeInHierarchy) return false;
                    }
                    _bulletOwners.Remove(bullet);
                }
                _bullets.Remove(view.Record.Id);
            }
            view.Native = null; return true;
        }

        private void UpdateBullets()
        {
            if (_session.IsHost)
            {
                if (_bullets.Count > 0)
                {
                    _bulletScratch.Clear();
                    foreach (var body in _bullets.Values) _bulletScratch.Add(body);
                    for (int i = 0; i < _bulletScratch.Count; i++)
                    {
                        var body = _bulletScratch[i];
                        var bullet = body.Native;
                        bool ended = bullet == null || !bullet.IsActive || !_bulletOwners.TryGetValue(bullet, out var owner) || !ReferenceEquals(owner, body);
                        if (ended)
                        {
                            if (!ReferenceEquals(bullet, null) && _bulletOwners.TryGetValue(bullet, out owner) && ReferenceEquals(owner, body)) _bulletOwners.Remove(bullet);
                            // Only carry the last impact/burst effect onto the reliable
                            // terminal record if it happened immediately before expiry;
                            // older ricochet effects must not replay at bullet retirement.
                            if (_inputs.HostTime - body.LastEventAt > 0.25)
                                body.State.Effect = "";
                            // Naturally expired bullets with no impact/burst VFX already retire on
                            // clients via StepBullet's host-clocked lifespan check — skip the redundant
                            // reliable Terminal=1 record and retire directly via batched World.Remove.
                            bool naturalExpiry = string.IsNullOrEmpty(body.State.Effect)
                                && body.State.Lifetime > 0f
                                && (_inputs.HostTime - body.BornAt) >= (body.State.Lifetime - 0.05);
                            if (naturalExpiry)
                            {
                                World.Remove(Scope, body.Id);
                            }
                            else
                            {
                                body.State.Terminal = 1;
                                var terminal = World.Update(body.Id, body.State.Serialize());
                                _states.SendRecordReliably(terminal); _retireAt[body.Id] = _inputs.HostTime + 1;
                            }
                            _bullets.Remove(body.Id);
                        }
                        else if (body.Ricochet != bullet.HasRicocheted || body.State.Lifetime != bullet.Lifespan)
                        { CaptureBulletMotion(body); World.Update(body.Id, body.State.Serialize()); }
                    }
                    _bulletScratch.Clear();
                }
            }
            else if (_predictedBullets.Count > 0)
            {
                _predictedBulletScratch.Clear();
                var localPlayer = _session.GetLocalPlayer();
                uint localLife = localPlayer?.LifeId ?? 0;
                uint localEpoch = localPlayer?.LoadoutEpoch ?? 0;
                double hostTime = _inputs.HostTime;
                foreach (var pair in _predictedBullets)
                    if (hostTime - pair.Value.BornAt > 2 || pair.Value.Life != localLife
                        || pair.Value.State.Epoch != localEpoch)
                        _predictedBulletScratch.Add(pair.Key);
                for (int i = 0; i < _predictedBulletScratch.Count; i++)
                    RejectPredictedBullet(_predictedBulletScratch[i]);
                _predictedBulletScratch.Clear();
            }
            _gunPresentation.Update(Time.unscaledTime);
        }

        // Barrel2.CleanUp clears Sound, and Unity's destroyed-object comparison
        // also rejects emitters destroyed before this expiry/reset/dispose pass.
        private static bool HasBarrelSound(Barrel2 barrel) =>
            barrel != null && BarrelSound.GetValue(barrel) is UnityEngine.Object sound && sound != null;

        private void PlayGunPresentation(Gun2 gun, int barrelIndex) => _gunPresentation.Play(gun, barrelIndex, Time.unscaledTime);

        private void RejectPredictedBullet(uint sequence)
        {
            if (!_predictedBullets.TryGetValue(sequence, out var prediction)) return;
            _predictedBullets.Remove(sequence);
            if (!ReferenceEquals(prediction.Native, null) && _bulletOwners.TryGetValue(prediction.Native, out var owner) && ReferenceEquals(owner, prediction))
            {
                _bulletOwners.Remove(prediction.Native);
                if (prediction.Native != null) prediction.Native.SetInactive();
                else if (prediction.Root != null) prediction.Root.SetActive(false);
            }
        }
    }
}
