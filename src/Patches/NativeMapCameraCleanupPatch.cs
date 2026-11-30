using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Falcon.Game2.Arena2.UI;
using Falcon.Game2.Cameras;
using HarmonyLib;
using UnityEngine;

namespace TCAMultiplayer.Patches
{
    // Native map-camera bookkeeping can outlive an arrow's Unity component.
    // Leave enumeration, dictionary clearing and all unrelated cleanup intact.
    internal static class NativeMapCameraCleanupPatch
    {
        private static Harmony _lifetimeHarmony;
        private static readonly MethodInfo Cleanup = AccessTools.DeclaredMethod(typeof(FalconMapCamera), "DestroyArrows", Type.EmptyTypes);
        private static readonly MethodInfo GameObjectGetter = AccessTools.PropertyGetter(typeof(Component), nameof(Component.gameObject));
        private static readonly MethodInfo Destroy = AccessTools.DeclaredMethod(typeof(UnityEngine.Object), nameof(UnityEngine.Object.Destroy), new[] { typeof(UnityEngine.Object) });

        private static MethodBase TargetMethod() => Cleanup
            ?? throw new MissingMethodException(typeof(FalconMapCamera).FullName, "DestroyArrows");

        internal static void Install()
        {
            if (_lifetimeHarmony != null) return;
            // Unity can disable the map camera after gameplay has been disposed.
            // This stateless native lifetime guard must survive that teardown;
            // it retains no session, game object or callback subscription.
            var harmony = new Harmony("com.tcamp.mod.native-map-lifetime");
            try
            {
                harmony.Patch(TargetMethod(), transpiler: new HarmonyMethod(
                    AccessTools.DeclaredMethod(typeof(NativeMapCameraCleanupPatch), nameof(Transpiler))));
                _lifetimeHarmony = harmony;
            }
            catch { harmony.UnpatchSelf(); throw; }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (__originalMethod == null || __originalMethod != Cleanup)
                throw new InvalidOperationException("Unexpected native map-camera cleanup target.");
            var locals = __originalMethod.GetMethodBody()?.LocalVariables;
            if (locals == null || locals.Count <= 1 || locals[1].LocalType != typeof(ArenaMapCursorArrow))
                throw ChangedShape();
            var codes = new List<CodeInstruction>(instructions);
            int match = -1;
            for (int i = 0; i < codes.Count; i++)
            {
                if (!Equals(codes[i].operand, GameObjectGetter)) continue;
                // A changed getter site must fail, even if another valid site exists.
                if (i == 0 || i + 1 >= codes.Count || match >= 0 || codes[i].opcode != OpCodes.Callvirt
                    || codes[i - 1].opcode != OpCodes.Ldloc_1
                    || codes[i + 1].opcode != OpCodes.Call || !Equals(codes[i + 1].operand, Destroy)
                    || codes[i].labels.Count != 0 || codes[i].blocks.Count != 0
                    || codes[i + 1].labels.Count != 0 || codes[i + 1].blocks.Count != 0) throw ChangedShape();
                match = i;
            }
            if (match < 0) throw ChangedShape();
            codes[match] = new CodeInstruction(codes[match]) { opcode = OpCodes.Call,
                operand = AccessTools.DeclaredMethod(typeof(NativeMapCameraCleanupPatch), nameof(DestroyArrowIfAlive)) };
            codes[match + 1] = new CodeInstruction(codes[match + 1]) { opcode = OpCodes.Nop, operand = null };
            return codes;
        }

        private static InvalidOperationException ChangedShape() =>
            new InvalidOperationException("Native map-camera arrow cleanup callsite changed; refusing an incomplete adapter.");

        private static void DestroyArrowIfAlive(ArenaMapCursorArrow arrow)
        {
            if (arrow != null) UnityEngine.Object.Destroy(arrow.gameObject);
        }
    }
}
