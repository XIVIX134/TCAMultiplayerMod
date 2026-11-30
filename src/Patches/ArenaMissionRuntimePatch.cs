using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Falcon.Damage;
using Falcon.Game2;
using Falcon.Game2.Arena2;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using HarmonyLib;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// In multiplayer Campaign PvE the host owns a single shared pilot pool for
    /// every player, and the mod decrements it once per confirmed death
    /// (CampaignPvEManager.NotifyAuthoritativePlayerDeath). The native runtime's
    /// destruction handler ALSO decrements PilotsAvailable for the local player's
    /// death and immediately fires OnArenaFail(AllPilotsLost) at zero — so the
    /// host's deaths are counted twice (3 pilots -> mission fails after 2 deaths)
    /// and the co-op mission can end while other players are still flying.
    ///
    /// HandleAnyDamageableDestroyed does two things: (1) the player-pilot
    /// decrement + fail, and (2) ticket-attrition damage for every destroyed unit.
    /// In MP Campaign PvE we skip the native handler and run only (2) ourselves, so
    /// the mod's shared-pool accounting is the single source of truth for pilots
    /// while attrition/objectives still work. In single-player the native handler
    /// runs unchanged.
    /// </summary>
    [HarmonyPatch(typeof(ArenaMissionRuntime), "HandleAnyDamageableDestroyed")]
    internal static class ArenaMissionRuntimePatch
    {
        /// <summary>Set by the session layer: true while running MP Campaign PvE.</summary>
        public static Func<bool> SuppressNativePilotLoss;

        /// <summary>
        /// Set by the session layer: true when this peer owns ticket attrition
        /// (the host). Clients must not compute attrition from their local
        /// mirror of the battle — puppet deaths, replicated building kills and
        /// locally-simulated AI fire would decrement tickets the host never
        /// confirmed ("attrition going down on the client but not the host").
        /// Client tickets come only from host CampaignAttritionEvent packets
        /// and runtime snapshots.
        /// </summary>
        public static Func<bool> IsAttritionAuthority;

        private static readonly MethodInfo ApplyTicketDamage =
            AccessTools.Method(typeof(ArenaMissionRuntime), "ApplyTicketDamageFromDestruction");

        [HarmonyPrefix]
        private static bool Prefix(ArenaMissionRuntime __instance, DestroyedEvent destroyedEvent)
        {
            if (__instance == null || SuppressNativePilotLoss?.Invoke() != true)
                return true; // single-player / non-campaign: run the native handler

            // Native HandleAnyDamageableDestroyed no-ops when MissionData is null
            // (e.g. a queued event during runtime teardown). Mirror that: skip the
            // original AND our ticket-damage call, which would NRE on null MissionData.
            if (__instance.MissionData == null)
                return false;

            // Co-op: the mod owns the pilot pool. On the host, run only the
            // ticket-attrition half of the native handler; skip the pilot
            // decrement + native fail. Clients skip both halves — their
            // tickets are set from host packets.
            if (IsAttritionAuthority?.Invoke() == true)
            {
                ApplyingTicketDamage = true;
                try { ApplyTicketDamage?.Invoke(__instance, new object[] { destroyedEvent }); }
                catch (Exception ex)
                {
                    var root = (ex as TargetInvocationException)?.InnerException ?? ex;
                    Log.Warning("CAMPAIGN-PVE", $"native ticket damage failed: {root.GetType().Name}: {root.Message}");
                }
                finally { ApplyingTicketDamage = false; }
            }
            return false; // skip the original (no native pilot decrement / fail)
        }

        /// <summary>Host: true for another human player's aircraft replica.</summary>
        public static Func<Falcon.Targeting.Target, bool> IsRemotePlayerTarget;
        [ThreadStatic] internal static bool ApplyingTicketDamage;
    }

    /// <summary>
    /// Native ticket damage recognizes only the host's own aircraft as "the player",
    /// so a mission's PlayerTicketCost (e.g. T02's free player losses) applied to the
    /// host alone while each client loss cost the aircraft's full attrition value.
    ///
    /// Transpiles ApplyTicketDamageFromDestruction directly instead of patching the
    /// tiny 38-IL-byte private IsPlayer(Target) helper, which Mono JIT can inline
    /// into ApplyTicketDamageFromDestruction.
    /// </summary>
    [HarmonyPatch(typeof(ArenaMissionRuntime), "ApplyTicketDamageFromDestruction")]
    internal static class ArenaMissionRuntimePlayerTicketPatch
    {
        private static readonly MethodInfo NativeIsPlayerTarget =
            AccessTools.Method(typeof(ArenaMissionRuntime), "IsPlayer", new[] { typeof(Target) });
        private static readonly MethodInfo ReplacementIsPlayerOrRemote =
            AccessTools.Method(typeof(ArenaMissionRuntimePlayerTicketPatch), nameof(IsPlayerOrRemote));

        internal static bool IsPlayerOrRemote(ArenaMissionRuntime runtime, Target target)
        {
            if (target == null) return false;
            if (UniAircraft.Player != null && target == UniAircraft.Player.Target) return true;
            return ArenaMissionRuntimePatch.ApplyingTicketDamage
                && ArenaMissionRuntimePatch.IsRemotePlayerTarget?.Invoke(target) == true;
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (var instruction in instructions)
            {
                if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt)
                    && NativeIsPlayerTarget != null
                    && Equals(instruction.operand, NativeIsPlayerTarget))
                {
                    replaced++;
                    yield return new CodeInstruction(OpCodes.Call, ReplacementIsPlayerOrRemote)
                        .WithLabels(instruction.labels)
                        .WithBlocks(instruction.blocks);
                }
                else
                {
                    yield return instruction;
                }
            }
            if (replaced == 0)
                Log.Warning("CAMPAIGN-PVE", "ApplyTicketDamageFromDestruction transpiler did not find IsPlayer(Target) call.");
        }
    }
}
