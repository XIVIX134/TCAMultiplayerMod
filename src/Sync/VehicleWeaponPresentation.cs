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
        private static readonly AccessTools.FieldRef<JVehicle2, List<Radar>> NativeVehicleRadars =
            AccessTools.FieldRefAccess<JVehicle2, List<Radar>>("Radars");

        internal static Radar GetRadar(Turret2 turret) =>
            (turret?.TargetingOverride ?? turret?.Targeting) is Turret2TargetingRadar targeting ? NativeRadar(targeting) : null;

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
            ApplyRadar(radar, state.RadarActive, state.RadarTargetId, resolveTarget);
        }

        internal static void ApplyRadar(Radar radar, bool radarActive, ulong radarTargetId, Func<ulong, Target> resolveTarget)
        {
            if (radar == null) return;
            if (!radarActive)
            {
                DeactivateRadar(radar);
                return;
            }
            // Native Radar.SetActive(true) unconditionally appends to static
            // Radar.ActiveRadars without deduplication; only call on transitions.
            if (!radar.IsActive)
                radar.SetActive(true);
            var target = radarTargetId != 0 ? resolveTarget?.Invoke(radarTargetId) : null;
            if (ReferenceEquals(target, null) || target == null)
            {
                if (!ReferenceEquals(radar.LockedTarget, null))
                    radar.UnlockTarget();
            }
            else if (!ReferenceEquals(radar.LockedTarget, target))
            {
                radar.LockTarget(target, checkAgainstRadar: false);
            }
        }

        internal static void DeactivateAllRadars(JVehicle2 vehicle)
        {
            if (ReferenceEquals(vehicle, null) || vehicle == null) return;
            var turrets = vehicle.Turrets;
            if (turrets != null)
            {
                for (int i = 0; i < turrets.Count; i++)
                    DeactivateRadar(GetRadar(turrets[i]));
            }
            var sensors = NativeVehicleRadars(vehicle);
            if (sensors != null)
            {
                for (int i = 0; i < sensors.Count; i++)
                    DeactivateRadar(sensors[i]);
            }
        }

        internal static void DeactivateRadar(Radar radar)
        {
            if (radar == null) return;
            if (!ReferenceEquals(radar.LockedTarget, null))
                radar.UnlockTarget();
            if (radar.IsActive)
                radar.SetActive(false);
            var active = Radar.ActiveRadars;
            if (active != null)
            {
                while (active.Remove(radar)) { }
            }
        }
    }
}
