using System;
using Falcon.Targeting;
using Falcon.Weapons;
using HarmonyLib;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// Native AA/cannon rounds with ExplodeOnTimeout self-destruct with a full
    /// explosion (VFX + Explosion.Trigger physics/damage pass) when their
    /// lifespan runs out — that includes timed-fuze flak, whose lifespan IS the
    /// fuze. On a CLIENT the simulated AI rounds are cosmetic (damage is host
    /// authoritative), so this patch keeps the native burst VFX — client turret
    /// fire mirrors the host's aim/trigger state, so bursts happen where and
    /// when the host's do — but skips the local damage/physics pass. The local
    /// player's own rounds and the host keep full native behaviour.
    /// </summary>
    [HarmonyPatch(typeof(Bullet2), nameof(Bullet2.ExplodeBullet))]
    internal static class BulletTimeoutPatch
    {
        /// <summary>
        /// Wired by the session layer: true when the given source Target is a
        /// host-owned campaign AI entity simulated locally (client only).
        /// </summary>
        public static Func<Target, bool> IsClientSimulatedAiSource;

        [HarmonyPrefix]
        private static bool Prefix(Bullet2 __instance)
        {
            try
            {
                if (__instance == null || __instance.Data == null)
                    return true;
                // Only end-of-life self-destructs: an impact explosion happens
                // before the lifespan runs out and must keep playing.
                if (!__instance.Data.ExplodeOnTimeout || __instance.FlightTime < __instance.Lifespan)
                    return true;
                if (IsClientSimulatedAiSource?.Invoke(__instance.FiredFrom) != true)
                    return true;

                // Native burst visual without the client-side damage pass.
                string fxName = __instance.Data.ExplodeFxName;
                if (!string.IsNullOrEmpty(fxName) && Bullet2Manager.Instance != null)
                    Bullet2Manager.Instance.SpawnEffect(fxName, __instance.Position, __instance.transform.rotation);

                __instance.SetInactive();
                return false; // skip Explosion.Trigger damage/physics pass
            }
            catch
            {
                return true; // never let the guard break native bullets
            }
        }
    }
}
