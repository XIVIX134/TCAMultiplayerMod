using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using HarmonyLib;

namespace TCAMultiplayer.Patches
{
    // Native 0.18.2.1T cleanup dereferences these managed (not Unity Object)
    // properties even on a partially initialized/damaged root. Same-life repair
    // must destroy that root without installing replacement sensors or shutting
    // down another aircraft's radar through a corrupt reference.
    [HarmonyPatch]
    internal static class NativeAircraftCleanupPatch
    {
        private static readonly MethodInfo OnDestroy = AccessTools.DeclaredMethod(typeof(UniAircraft), "OnDestroy", Type.EmptyTypes);
        private static readonly MethodInfo FinalDestroy = AccessTools.DeclaredMethod(typeof(UniAircraft), "FinalDestroyAircraft", Type.EmptyTypes);
        private static readonly MethodInfo RadarGetter = AccessTools.PropertyGetter(typeof(UniAircraft), nameof(UniAircraft.Radar));
        private static readonly MethodInfo WarningGetter = AccessTools.PropertyGetter(typeof(UniAircraft), nameof(UniAircraft.ThreatWarning));
        private static readonly MethodInfo RadarSetActive = AccessTools.Method(typeof(Radar), nameof(Radar.SetActive), new[] { typeof(bool) });
        private static readonly MethodInfo WarningSetActive = AccessTools.Method(typeof(ThreatWarning), nameof(ThreatWarning.SetActive), new[] { typeof(bool) });

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return OnDestroy ?? throw new MissingMethodException(typeof(UniAircraft).FullName, "OnDestroy");
            yield return FinalDestroy ?? throw new MissingMethodException(typeof(UniAircraft).FullName, "FinalDestroyAircraft");
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (__originalMethod == null || (__originalMethod != OnDestroy && __originalMethod != FinalDestroy))
                throw new InvalidOperationException("Unexpected native aircraft cleanup target.");

            var codes = new List<CodeInstruction>(instructions);
            int radar = -1, warning = -1;
            for (int i = 3; i < codes.Count; i++)
            {
                if (Matches(codes, i, RadarGetter, RadarSetActive))
                {
                    if (radar != -1) throw ChangedShape(__originalMethod);
                    radar = i;
                }
                if (Matches(codes, i, WarningGetter, WarningSetActive))
                {
                    if (warning != -1) throw ChangedShape(__originalMethod);
                    warning = i;
                }
            }
            // Validate both sites before changing any instruction. A different
            // native build/earlier transpiler must not get a partial cleanup fix.
            if (radar == -1 || warning == -1) throw ChangedShape(__originalMethod);
            ReplaceCall(codes, radar, nameof(SetRadarActiveIfOwned));
            ReplaceCall(codes, warning, nameof(SetWarningActiveIfOwned));
            // Both original indices have been replaced before insertion can move
            // either one. Both sequences already have sensor+false on the stack;
            // supply the retiring aircraft without shifting the earlier index.
            codes.Insert(Math.Max(radar, warning), new CodeInstruction(OpCodes.Ldarg_0));
            codes.Insert(Math.Min(radar, warning), new CodeInstruction(OpCodes.Ldarg_0));
            return codes;
        }

        private static bool Matches(List<CodeInstruction> codes, int call, MethodInfo getter, MethodInfo setter)
        {
            if (codes[call - 3].opcode != OpCodes.Ldarg_0
                || codes[call - 2].opcode != OpCodes.Call || !Equals(codes[call - 2].operand, getter)
                || codes[call - 1].opcode != OpCodes.Ldc_I4_0
                || codes[call].opcode != OpCodes.Callvirt || !Equals(codes[call].operand, setter)) return false;
            // No branch or exception boundary may enter midway through the
            // verified this.get_Sensor(), false sequence. Labels on its start
            // and all surrounding native control flow remain untouched.
            for (int i = call - 2; i <= call; i++)
                if (codes[i].labels.Count != 0 || codes[i].blocks.Count != 0) return false;
            return true;
        }

        private static void ReplaceCall(List<CodeInstruction> codes, int index, string wrapper)
        {
            // Clone to retain Harmony metadata without mutating its input stream.
            codes[index] = new CodeInstruction(codes[index])
            {
                opcode = OpCodes.Call,
                operand = AccessTools.DeclaredMethod(typeof(NativeAircraftCleanupPatch), wrapper)
            };
        }

        private static InvalidOperationException ChangedShape(MethodBase method) =>
            new InvalidOperationException("Native aircraft cleanup callsites changed in " + method.Name + "; refusing an incomplete adapter.");

        private static void SetRadarActiveIfOwned(Radar radar, bool active, UniAircraft retiringAircraft)
        {
            if (ReferenceEquals(retiringAircraft, null)) return;
            var owner = retiringAircraft.Target;
            // Target is a managed field and OwnTarget a field-backed getter.
            // During OnDestroy the owned Unity target/root may already compare
            // equal to null or have deferredDestroy set. That does not break its
            // ownership identity or excuse leaving its radar registered. Actual
            // null/null, however, is not evidence that this aircraft owns it.
            if (ReferenceEquals(owner, null)) return;
            if (radar != null && ReferenceEquals(radar.OwnTarget, owner))
                radar.SetActive(active);
            // A lost main Radar reference does not erase the same owned sensor
            // retained by its warning helper. Retire that existing registration
            // too, without touching a foreign helper or disabling one twice.
            var paired = retiringAircraft.ThreatWarning?.OwnRadar;
            if (paired != null && !ReferenceEquals(paired, radar) && ReferenceEquals(paired.OwnTarget, owner))
                paired.SetActive(active);
        }
        private static void SetWarningActiveIfOwned(ThreatWarning warning, bool active, UniAircraft retiringAircraft)
        {
            if (warning == null || ReferenceEquals(retiringAircraft, null)) return;
            var owner = retiringAircraft.Target;
            if (!ReferenceEquals(owner, null) && ReferenceEquals(warning.OwnRadar?.OwnTarget, owner))
                warning.SetActive(active);
        }
    }
}
