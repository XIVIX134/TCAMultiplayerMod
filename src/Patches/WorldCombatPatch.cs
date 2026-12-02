using System;
using Falcon.Targeting;
using HarmonyLib;
using UnityEngine;
using Falcon.Weapons;
using Falcon.Stores;
using Falcon.Vehicles;

namespace TCAMultiplayer.Patches
{
    [HarmonyPatch]
    internal static class WorldCombatPatch
    {
        internal static Func<CountermeasureLauncher, bool, bool> Countermeasure;
        internal static Action<Component, Vector3> CountermeasureCreated;
        internal static Func<Falcon.Vehicles.WingDamage, bool> DetachPart;
        internal static Func<bool> RandomDamage;
        internal static Func<Gun2, Vector3, Vector3, bool> GunShot;
        internal static Action GunShotFinished;
        internal static Action<Bullet2> BulletCreated;
        internal static Func<Bullet2, float, bool> BulletStep;
        internal static Action<Bullet2> BulletStepFinished;
        internal static Action<Bullet2, Vector3, Quaternion, string> BulletImpact;
        internal static Func<FireControl, bool> ReleaseWeapon;
        internal static Action ReleaseFinished;
        internal static Action<Munition> MunitionCreated;
        internal static Action<Munition, Vector3, bool> MunitionEnded;
        internal static Action<Bomblet, StoreData> BombletCreated;
        internal static Action<Bomblet, Vector3> BombletEnded;
        internal static Func<Falcon.World.WorldCraters2, int> BeforeCrater;
        internal static Action<Falcon.World.WorldCraters2, int> AfterCrater;
        internal static Action<Falcon.World.WorldCraters2> CratersCleared;
        internal static Action<Falcon.UniversalAircraft.UniAircraft> GameplaySettingsApplied;
        internal static Func<Launcher, bool> AutomaticReload;
        internal static Func<bool> RadarHudReady;
        internal static Func<Target, Target, bool> AllowPlayerCombatHit;
        private static readonly Collider[] _ffaProximityHits = new Collider[8];

        // Native HUD code dereferences Radar even while a scoped repair is
        // waiting for an open native rearm dialog to relinquish the aircraft.
        // Do not render from missing/foreign helpers or alter world readiness.
        private static bool RadarHud() => RadarHudReady?.Invoke() != false;
        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.Game2.UI.HUD.GameHUDRadar), "LateUpdate")]
        private static bool RadarHudDisplay() => RadarHud();
        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.Game2.UI.HUD.GameHUD), "Update")]
        private static bool RadarHudUpdate() => RadarHud();
        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.Game2.UI.HUD.GameHUD), "FixedUpdate")]
        private static bool RadarHudFixed() => RadarHud();

        [HarmonyPostfix, HarmonyPatch(typeof(Falcon.UniversalAircraft.UniAircraft), "ApplyGameplaySettings")]
        private static void GameplaySettings(Falcon.UniversalAircraft.UniAircraft __instance) => GameplaySettingsApplied?.Invoke(__instance);
        [HarmonyPrefix, HarmonyPatch(typeof(Launcher), "ReloadLauncher")]
        private static bool Reload(Launcher __instance, ref System.Collections.Generic.List<Store> newlyLoadedStores)
        {
            if (AutomaticReload?.Invoke(__instance) != false) return true;
            if (newlyLoadedStores == null) newlyLoadedStores = new System.Collections.Generic.List<Store>();
            else newlyLoadedStores.Clear();
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.World.WorldCraters2), "SpawnCrater")]
        private static bool CraterStarting(Falcon.World.WorldCraters2 __instance, out int __state)
        { __state = BeforeCrater?.Invoke(__instance) ?? -1; return __state != -2; }
        [HarmonyPostfix, HarmonyPatch(typeof(Falcon.World.WorldCraters2), "SpawnCrater")]
        private static void CraterFinished(Falcon.World.WorldCraters2 __instance, int __state)
        { if (__state >= 0) AfterCrater?.Invoke(__instance, __state); }
        [HarmonyPostfix, HarmonyPatch(typeof(Falcon.World.WorldCraters2), "ClearCraters")]
        private static void ClearCraters(Falcon.World.WorldCraters2 __instance) => CratersCleared?.Invoke(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(FireControl), "ReleaseWeapon")]
        private static bool Release(FireControl __instance) => ReleaseWeapon?.Invoke(__instance) ?? true;
        [HarmonyFinalizer, HarmonyPatch(typeof(FireControl), "ReleaseWeapon")]
        private static void AfterRelease() => ReleaseFinished?.Invoke();
        [HarmonyPrefix, HarmonyPatch(typeof(Munition), "Launch")]
        private static void BeforeLaunch(Munition __instance, out bool __state) => __state = __instance.IsLaunched;
        [HarmonyPostfix, HarmonyPatch(typeof(Munition), "Launch")]
        private static void Launched(Munition __instance, bool __state) { if (!__state && __instance.IsLaunched) MunitionCreated?.Invoke(__instance); }
        [HarmonyPrefix, HarmonyPatch(typeof(Munition), "Explode")]
        private static void Exploding(Munition __instance, Vector3 impactPoint, bool isAirburst) => MunitionEnded?.Invoke(__instance, impactPoint, isAirburst);
        [HarmonyPrefix, HarmonyPatch(typeof(Munition), "SelfDestruct")]
        private static void SelfDestructing(Munition __instance) => MunitionEnded?.Invoke(__instance, __instance.transform.position, true);
        [HarmonyPrefix, HarmonyPatch(typeof(Munition), "ExplodeFakeToHideModel")]
        private static void OpeningCluster(Munition __instance, Vector3 impactPoint) => MunitionEnded?.Invoke(__instance, impactPoint, true);
        [HarmonyPostfix, HarmonyPatch(typeof(Bomblet), "Launch")]
        private static void ChildLaunched(Bomblet __instance, StoreData data) => BombletCreated?.Invoke(__instance, data);
        [HarmonyPrefix, HarmonyPatch(typeof(Bomblet), "Explode")]
        private static void ChildExploding(Bomblet __instance, Vector3 impactPoint) => BombletEnded?.Invoke(__instance, impactPoint);

        [HarmonyPrefix, HarmonyPatch(typeof(Gun2), "FireBullet")]
        private static bool FireGun(Gun2 __instance, Vector3 firePointPosition, Vector3 firePointForward)
            => GunShot?.Invoke(__instance, firePointPosition, firePointForward) ?? true;
        [HarmonyFinalizer, HarmonyPatch(typeof(Gun2), "FireBullet")]
        private static void AfterGun() => GunShotFinished?.Invoke();
        [HarmonyPostfix, HarmonyPatch(typeof(Bullet2Manager), "FireBullet")]
        private static void CreatedBullet(Bullet2 __result) => BulletCreated?.Invoke(__result);
        [HarmonyPrefix, HarmonyPatch(typeof(Bullet2), "UpdateBullet")]
        private static bool StepBullet(Bullet2 __instance, float deltaTime) => BulletStep?.Invoke(__instance, deltaTime) ?? true;
        [HarmonyFinalizer, HarmonyPatch(typeof(Bullet2), "UpdateBullet")]
        private static void AfterStepBullet(Bullet2 __instance) => BulletStepFinished?.Invoke(__instance);
        [HarmonyPostfix, HarmonyPatch(typeof(Bullet2), "PlayImpactEffects")]
        private static void Impact(Bullet2 __instance, Vector3 impactedPoint, Quaternion impactRotation, PhysicMaterial hitMaterial, bool isPenetratingHit)
        {
            string effect = __instance.Data.HitFxName;
            if (isPenetratingHit) effect = __instance.Data.PenetrateFxName;
            else if (hitMaterial != null && Falcon.World.MaterialLibrary.Library.IsGround(hitMaterial)) effect = __instance.Data.GroundImpactFxName;
            else if (hitMaterial != null && Falcon.World.MaterialLibrary.Library.IsWater(hitMaterial)) effect = __instance.Data.WaterImpactFxName;
            BulletImpact?.Invoke(__instance, impactedPoint, impactRotation, effect);
        }
        [HarmonyPrefix, HarmonyPatch(typeof(Bullet2), "ExplodeBullet")]
        private static void BulletExplosion(Bullet2 __instance, Vector3 explodePosition, Quaternion explodeRotation, bool playEffect)
        {
            if (playEffect) BulletImpact?.Invoke(__instance, explodePosition, explodeRotation, __instance.Data.ExplodeFxName);
        }

        // In 3+ player Free-For-All, all non-host player aircraft share Coalition.Red on the host.
        // Native Bullet2.IsEnemyCoalitionHit and Munition proximity fuze skip same-coalition hits,
        // which made clients unable to shoot each other with guns or proximity-detonate missiles.
        // Defer player-vs-player eligibility to host session rules (FreeForAll / TeamDogfight / PvE).
        [HarmonyPostfix, HarmonyPatch(typeof(Bullet2), "IsEnemyCoalitionHit")]
        private static void BulletCoalitionHit(ref RaycastHit hit, Target firedFrom, ref bool __result)
        {
            if (__result || AllowPlayerCombatHit == null || firedFrom == null || hit.collider == null) return;
            var victim = hit.collider.GetComponentInParent<Target>();
            if (victim != null && AllowPlayerCombatHit(firedFrom, victim))
                __result = true;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(Munition), "FixedUpdate")]
        private static void MunitionFfaProximity(Munition __instance)
        {
            if (AllowPlayerCombatHit == null || __instance == null || !__instance.IsLaunched || __instance.HasExploded)
                return;
            var warhead = __instance.Data?.Warhead;
            if (warhead == null || warhead.Fuze != FuzeType.Proximity || __instance.SecondsSinceLaunch < warhead.ArmTime)
                return;
            var ownship = __instance.Ownship;
            if (ownship == null) return;
            int mask = Falcon.Constants.LayerIDs.Aircraft.Mask | Falcon.Constants.LayerIDs.Hitbox.Mask;
            int count = Physics.OverlapSphereNonAlloc(__instance.transform.position, warhead.ProximityDistance, _ffaProximityHits, mask);
            for (int i = 0; i < count; i++)
            {
                var col = _ffaProximityHits[i];
                if (col == null) continue;
                var victim = col.GetComponentInParent<Target>();
                if (victim != null && victim.Coalition == ownship.Coalition && AllowPlayerCombatHit(ownship, victim))
                {
                    __instance.Explode(__instance.transform.position, inflictDamage: true, isAirburst: true);
                    break;
                }
            }
        }

        // Remote player aircraft are owner-simulated. The host's interpolated replica
        // still collides, but its contact must not add damage, craters, destroyedBy
        // state or collision sparks the owner never took; owners report their own
        // environmental damage through world input.
        internal static Func<Component, bool> RemoteContact;
        internal static bool InRemoteContact => false;
        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.UniversalAircraft.UniAircraft), "HandleFuselageImpact")]
        private static bool FuselageImpact(Falcon.UniversalAircraft.UniAircraft __instance)
            => RemoteContact?.Invoke(__instance) != true;
        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.UniversalAircraft.UniAircraft), "HandleFuselageScrape")]
        private static bool FuselageScrape(Falcon.UniversalAircraft.UniAircraft __instance)
            => RemoteContact?.Invoke(__instance) != true;
        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.Effects.CollisionEffects), "OnCollisionStay")]
        private static bool CollisionEffectsStay(Falcon.Effects.CollisionEffects __instance)
            => RemoteContact?.Invoke(__instance) != true;
        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.Vehicles.WingDamage), "HandleCollisionImpact")]
        private static bool WingImpact(Falcon.Vehicles.WingDamage __instance, ref bool __result)
        {
            if (RemoteContact?.Invoke(__instance) != true) return true;
            __result = false; return false;
        }
        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.Vehicles.WingDamage), "HandleCollisionConstant")]
        private static bool WingContact(Falcon.Vehicles.WingDamage __instance) => RemoteContact?.Invoke(__instance) != true;

        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.Vehicles.WingDamage), "DestroyWing")]
        private static bool DestroyWing(Falcon.Vehicles.WingDamage __instance) => DetachPart?.Invoke(__instance) ?? true;
        [HarmonyPrefix, HarmonyPatch(typeof(Falcon.UniversalAircraft.UniAircraft), "DestroyPartsAtRandom")]
        private static bool DestroyRandomParts() => RandomDamage?.Invoke() ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(CountermeasureLauncher), "FireFlare")]
        private static bool FireFlare(CountermeasureLauncher __instance) => Countermeasure?.Invoke(__instance, true) ?? true;
        [HarmonyPrefix, HarmonyPatch(typeof(CountermeasureLauncher), "FireChaff")]
        private static bool FireChaff(CountermeasureLauncher __instance) => Countermeasure?.Invoke(__instance, false) ?? true;
        [HarmonyPostfix, HarmonyPatch(typeof(Falcon.Targeting.Flare), "FireFlare")]
        private static void FlareCreated(Falcon.Targeting.Flare __instance, Vector3 velocity) => CountermeasureCreated?.Invoke(__instance, velocity);
        [HarmonyPostfix, HarmonyPatch(typeof(Chaff), "FireChaff")]
        private static void ChaffCreated(Chaff __instance, Vector3 velocity) => CountermeasureCreated?.Invoke(__instance, velocity);
    }
}
