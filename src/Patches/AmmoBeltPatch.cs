using System;
using Falcon.Stores;
using Falcon.Weapons;
using HarmonyLib;

namespace TCAMultiplayer.Patches
{
    [HarmonyPatch]
    internal static class AmmoBeltPatch
    {
        internal static Func<StoresManagement, string, bool> Select;
        internal static Action<Gun2> Fired;

        [HarmonyPrefix, HarmonyPatch(typeof(StoresManagement), "LoadAmmoBelt")]
        private static bool Selecting(StoresManagement __instance, string beltName)
            => Select?.Invoke(__instance, beltName) ?? true;

        // BulletCreated occurs before Gun2 decrements Ammo. Snapshot only after
        // the native method finishes, including its actual mixed-belt cursor.
        [HarmonyFinalizer, HarmonyPatch(typeof(Gun2), "FireBullet")]
        private static void Finished(Gun2 __instance, Exception __exception)
        {
            if (__exception == null) Fired?.Invoke(__instance);
        }
    }
}
