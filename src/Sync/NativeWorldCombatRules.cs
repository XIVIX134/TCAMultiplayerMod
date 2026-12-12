using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Weapons;
using HarmonyLib;
using UnityEngine;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private static readonly AccessTools.FieldRef<Launcher, Target> LauncherOwner = AccessTools.FieldRefAccess<Launcher, Target>("Ownship");

        private bool IsPlayerAircraft(UniAircraft aircraft) => aircraft != null
            && (aircraft == _localAircraft() || aircraft == UniAircraft.Player || _remotes.IsRemoteTarget(aircraft.Target));

        private void ApplyOnlineCombatSettings(UniAircraft aircraft)
        {
            if (!Active || !IsPlayerAircraft(aircraft)) return;
            foreach (var damage in aircraft.GetComponentsInChildren<Falcon.Damage.Damageable>(true))
            {
                damage.DifficultyMultiplier = 1;
                damage.IsInvincible = false;
            }
            ApplyOnlineAmmoLimits(aircraft);
        }

        private void ApplyOnlineAmmoLimits(UniAircraft aircraft)
        {
            if (aircraft == null) return;
            var gun = aircraft.FireControl?.Gun;
            if (gun != null)
            {
                gun.UseAmmo = gun.GunData.UseAmmo;
                gun.Ammo = Mathf.Clamp(gun.Ammo, 0, gun.GunData.AmmoCount);
            }
            var cm = aircraft.Countermeasures;
            if (cm != null)
            {
                cm.UseAmmo = true;
                FlareAmmo(cm) = Mathf.Clamp(cm.GetFlareCount(), 0, cm.FlareMaxAmmo);
                ChaffAmmo(cm) = Mathf.Clamp(cm.GetChaffAmmo(), 0, cm.ChaffMaxAmmo);
            }
            if (aircraft.Stores?.StationToLaunchers != null)
                foreach (var launcher in aircraft.Stores.StationToLaunchers.Values) launcher.ReloadsLeft = 0;
        }

        private bool AllowAutomaticReload(Launcher launcher)
        {
            if (!Active || (launcher != null && ReferenceEquals(launcher, _refillingStation))) return true;
            var target = LauncherOwner(launcher);
            return target == null || !IsPlayerAircraft(target.GetComponentInParent<UniAircraft>());
        }
    }
}
