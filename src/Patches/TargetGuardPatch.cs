using System;
using Falcon.Targeting;
using HarmonyLib;
using UnityEngine;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// In multiplayer, host-authoritative campaign AI entities are destroyed
    /// directly (AircraftSpawner.DestroyCampaignAircraft / CampaignEntityStateManager
    /// puppets) rather than through the native death sequence. The player's radar
    /// keeps such a Target in Radar.DetectedTargets, and the HUD/selection logic can
    /// hold a reference to it, after its GameObject is already gone.
    ///
    /// Target caches its Transform in Awake (Transform = base.transform), so once the
    /// object is destroyed, Target.Position dereferences a fake-null Transform and
    /// Target.IsTargetable reads a destroyed Behaviour's `enabled`. Both then throw
    /// NullReferenceException every FixedUpdate from GameHUD.RunTargetBoxLogic and
    /// UniAircraft.GetSelectableTargets — hundreds of errors that stall the HUD.
    ///
    /// These finalizers make the two hot accessors null-safe for ANY destroyed
    /// target, regardless of how it was destroyed: a dead target reports a zero
    /// position and "not targetable", so it's harmlessly culled/skipped. Reporting
    /// IsTargetable=false also lets the radar's own pruning (which checks
    /// targetability) finally run — it was throwing before it could drop the target.
    /// In single-player these never trigger because targets die cleanly.
    /// </summary>
    [HarmonyPatch]
    internal static class TargetGuardPatch
    {
        [HarmonyPatch(typeof(Target), nameof(Target.Position), MethodType.Getter)]
        [HarmonyFinalizer]
        static Exception SafePosition(ref Vector3 __result, Exception __exception)
        {
            if (__exception != null)
                __result = Vector3.zero;
            return null; // swallow: a destroyed target has no position
        }

        [HarmonyPatch(typeof(Target), nameof(Target.IsTargetable), MethodType.Getter)]
        [HarmonyFinalizer]
        static Exception SafeIsTargetable(ref bool __result, Exception __exception)
        {
            if (__exception != null)
                __result = false;
            return null; // swallow: a destroyed target isn't targetable
        }
    }
}
