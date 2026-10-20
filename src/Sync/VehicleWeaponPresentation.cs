using System;
using System.Collections.Generic;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.Vehicles;
using HarmonyLib;
using TCAMultiplayer.Protocol;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    internal static class VehicleWeaponPresentation
    {
        private static readonly AccessTools.FieldRef<Turret2TargetingRadar, Radar> NativeRadar =
            AccessTools.FieldRefAccess<Turret2TargetingRadar, Radar>("Radar");
        private static readonly AccessTools.FieldRef<VehicleLauncher, Queue<Munition>> LoadedMissiles =
            AccessTools.FieldRefAccess<VehicleLauncher, Queue<Munition>>("Missiles");

        internal static Radar GetRadar(Turret2 turret) =>
            turret?.Targeting is Turret2TargetingRadar targeting ? NativeRadar(targeting) : null;

        internal static void Apply(Turret2 turret, TurretAimState state, Func<ulong, Target> resolveTarget)
        {
            if ((state.Flags & TurretAimState.FlagLauncherState) != 0 && turret.Launcher != null)
            {
                var missiles = LoadedMissiles(turret.Launcher);
                if (missiles.Count < state.LauncherMissiles)
                    turret.Launcher.ReloadLauncher(useReload: false);
                while (missiles.Count > state.LauncherMissiles)
                {
                    var missile = missiles.Dequeue();
                    if (missile != null) UnityEngine.Object.Destroy(missile.gameObject);
                }
            }

            var radar = GetRadar(turret);
            if (radar == null || (state.Flags & TurretAimState.FlagRadarState) == 0) return;
            radar.SetActive(state.RadarActive);
            var target = state.RadarActive ? resolveTarget?.Invoke(state.RadarTargetId) : null;
            if (target == null)
                radar.UnlockTarget();
            else if (radar.LockedTarget != target)
                radar.LockTarget(target, checkAgainstRadar: false);
        }
    }
}
