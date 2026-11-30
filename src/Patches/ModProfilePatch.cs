using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Falcon;
using Falcon.Constants;
using HarmonyLib;
using TCAMultiplayer.Compatibility;

namespace TCAMultiplayer.Patches
{
    [HarmonyPatch(typeof(GameData), nameof(GameData.SaveNewModLoadOrder))]
    internal static class ModProfileNormalOrderPatch
    {
        // Native discovery may append unrelated folders. Returning to the user's setup must not
        // persist those automatic edits; explicit changes after initial loading still save normally.
        static bool Prefix() => !ModProfileRuntime.PreserveNormalOrder || ModProfileRuntime.IsProfileActive;
    }
    [HarmonyPatch]
    internal static class ModProfilePathPatch
    {
        internal static MethodInfo LoaderMoveNext => AccessTools.Method(typeof(GameData), "LoadAllGameData")
            .GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return LoaderMoveNext;
            yield return AccessTools.Method(typeof(GameData), "ReadModLoadOrderFile");
            yield return AccessTools.Method(typeof(GameData), "SaveNewModLoadOrder");
        }
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            int roots = 0, orders = 0, workshop = 0;
            foreach (var code in instructions)
            {
                if (code.opcode == OpCodes.Ldsfld && code.operand is FieldInfo field && field.DeclaringType == typeof(Directories))
                {
                    if (field.Name == "ModsLoadPath") { code.opcode = OpCodes.Call; code.operand = AccessTools.Method(typeof(ModProfileRuntime), nameof(ModProfileRuntime.ModsPath)); roots++; }
                    if (field.Name == "ModLoadOrderFilePath") { code.opcode = OpCodes.Call; code.operand = AccessTools.Method(typeof(ModProfileRuntime), nameof(ModProfileRuntime.OrderPath)); orders++; }
                }
                yield return code;
                bool steam = code.operand is FieldInfo f && f.Name == "IsInitialized" && f.DeclaringType.Name == "SteamStuff"
                    || code.operand is MethodInfo m && m.Name == "get_IsInitialized" && m.DeclaringType.Name == "SteamStuff";
                if (steam) { yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ModProfileRuntime), nameof(ModProfileRuntime.IncludeWorkshop))); workshop++; }
            }
            if (__originalMethod == LoaderMoveNext ? roots != 2 || workshop != 1 : orders == 0)
                throw new InvalidOperationException("The native mod loader changed; refusing an incomplete profile adapter.");
        }
    }
    [HarmonyPatch(typeof(GameData), "LoadAllGameData")]
    internal static class ModProfileLoadBeginPatch
    {
        static void Prefix(bool forceReload)
        {
            if (forceReload || !(bool)AccessTools.Field(typeof(GameData), "WasInitialLoadCompleted").GetValue(null)) ModProfileRuntime.BeginLoad();
        }
    }
    [HarmonyPatch]
    internal static class ModProfileLoadEndPatch
    {
        static MethodBase TargetMethod() => ModProfilePathPatch.LoaderMoveNext;
        static void Postfix(object __instance)
        {
            if ((int)AccessTools.Field(__instance.GetType(), "<>1__state").GetValue(__instance) == -2) ModProfileRuntime.EndLoad();
        }
    }
    [HarmonyPatch(typeof(GameMod), nameof(GameMod.LoadData))]
    internal static class ModProfileSourceWatchPatch
    {
        static void Prefix(GameMod __instance) => ModProfileRuntime.BeforeModLoad(__instance);
    }
}
