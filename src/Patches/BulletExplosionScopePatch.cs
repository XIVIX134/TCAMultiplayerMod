using Falcon.Weapons;
using HarmonyLib;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// Marks when the call stack is inside Bullet2.ExplodeBullet, so the
    /// explosion-sync layer can tell bullet-origin Explosion.Trigger events
    /// (impacts, flak airbursts, timeout self-destructs) apart from bombs,
    /// missiles, and vehicle deaths. Every peer already simulates every gun's
    /// rounds locally (native player guns, GunSync remote players, host-gated
    /// campaign turret fire), so bullet explosions must never replicate — the
    /// receiver renders its own copy, and the size heuristics previously used
    /// let heavy flak through (measured 10-16 ExplosionSync/s of AA fire
    /// double-rendering on clients as ExplosionAirMedium spam).
    /// Explosion.Trigger raises OnExplosion before its first await, so the
    /// event runs synchronously inside this scope.
    /// </summary>
    [HarmonyPatch(typeof(Bullet2), nameof(Bullet2.ExplodeBullet))]
    internal static class BulletExplosionScopePatch
    {
        private static int _depth;

        public static bool Active => _depth > 0;

        [HarmonyPriority(Priority.First)]
        [HarmonyPrefix]
        private static void Prefix() => _depth++;

        // Finalizer (not postfix) so the depth unwinds even if the native
        // method throws mid-explosion.
        [HarmonyFinalizer]
        private static void Finalizer() => _depth = _depth > 0 ? _depth - 1 : 0;
    }
}
