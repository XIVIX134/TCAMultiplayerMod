using HarmonyLib;
using Falcon.Damage;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// Routes every native damage application through the session's world authority.
    /// Outside a session (no authority installed) native damage runs unchanged.
    /// Network-applied canonical damage raises <see cref="NetworkDamageDepth"/> to bypass it.
    /// </summary>
    [HarmonyPatch(typeof(Damageable))]
    internal static class DamagePatch
    {
        public static int NetworkDamageDepth;
        internal static System.Func<Damageable, DamageSource, bool, bool> WorldAuthority;

        [HarmonyPrefix]
        [HarmonyPatch("ApplyDamageFromImpact")]
        static bool ApplyDamageFromImpactPrefix(Damageable __instance, DamageSource damageSource)
            => WorldAuthority == null || NetworkDamageDepth > 0 || WorldAuthority(__instance, damageSource, false);

        [HarmonyPrefix]
        [HarmonyPatch("ApplyDamageFromExplosion")]
        static bool ApplyDamageFromExplosionPrefix(Damageable __instance, DamageSource damageSource)
            => WorldAuthority == null || NetworkDamageDepth > 0 || WorldAuthority(__instance, damageSource, true);
    }
}
