using System;
using Falcon.Constants;
using Falcon.Effects;
using Falcon.Utilities;
using HarmonyLib;
using UnityEngine;

namespace TCAMultiplayer.Patches
{
    [HarmonyPatch(typeof(Debris), nameof(Debris.SeparateAndPhysicalize), new Type[]
        { typeof(GameObject), typeof(Rigidbody), typeof(Debris.Effect), typeof(float), typeof(float), typeof(float) })]
    internal static class DebrisPhysicalizationPatch
    {
        // F-15A GearBackR's WingModel is also MainWheelR's collateral. Native wing
        // destruction physicalizes it, then the wheel callback physicalizes it again.
        // DebrisPart is installed at the END of the verified native helper, after
        // physics, colliders and effects. Reuse only that completed, detached debris;
        // a Rigidbody alone must not skip native destruction initialization.
        private static bool Prefix(GameObject debris, ref Rigidbody __result)
        {
            if (debris == null || debris.transform.parent != null
                || debris.layer != LayerIDs.Debris.ID || debris.GetComponent<DebrisPart>() == null)
                return true;

            var body = debris.GetComponent<Rigidbody>();
            if (body == null) return true;

            __result = body;
            return false;
        }
    }
}
