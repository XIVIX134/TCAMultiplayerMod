using System;
using System.Reflection;
using Falcon.Game2;
using Falcon.Game2.Cameras;
using HarmonyLib;
using Rewired;
using TMPro;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Patches
{
    /// <summary>
    /// Guards native camera transitions during multiplayer ejection, death,
    /// camera-mode cycling, and map-respawn/briefing screens:
    /// 1. Prevents native NREs in FalconCameraController.UpdateCameraText when
    ///    viewing an ejected PilotProxy (Target == null) or a remote/unowned
    ///    Munition (Ownship == null), which otherwise aborts OnOwnshipEjected
    ///    or leaves all cameras shut down after ShutdownAllCameras().
    /// 2. Clears stale Cockpit.UsePadlockMode before FalconCameraController.Update
    ///    dereferences PlayerAircraft.Radar after local death/despawn.
    /// 3. Prevents native NRE in FalconWeaponCamera.FixedUpdate when Mounted
    ///    loses its ViewedMunition on ejection or destruction.
    /// 4. Blocks interactive camera-switch hotkeys while the Map Respawn or
    ///    Campaign Briefing menu owns the screen so F1-F11 cannot tear down
    ///    MapCam behind the menu.
    /// 5. Provides EnsurePhotoModeStopped() so active Photo Mode never silently
    ///    blocks SwitchToMapCamera() or respawn SwitchToCockpit().
    /// </summary>
    [HarmonyPatch]
    internal static class CameraLifecyclePatch
    {
        private const string Tag = "CAM-PATCH";

        public static Func<bool> IsMultiplayerSession;
        public static Func<bool> BlockCameraSwitchHotkeys;

        private static readonly FieldInfo CockpitField =
            AccessTools.Field(typeof(FalconCameraController), "Cockpit");
        private static readonly FieldInfo CameraTextField =
            AccessTools.Field(typeof(FalconCameraController), "CameraText");
        private static readonly FieldInfo WeaponStateField =
            AccessTools.Field(typeof(FalconWeaponCamera), "State");

        internal static bool ShouldSkipCameraText(bool hasViewTarget, bool isMunition, bool hasMunitionOwnship, bool hasTarget)
        {
            if (!hasViewTarget) return false;
            return isMunition ? !hasMunitionOwnship : !hasTarget;
        }

        internal static bool ShouldResetPadlock(bool isMultiplayer, bool padlockEnabled, bool hasPlayerAircraft, bool hasRadar)
        {
            return isMultiplayer && padlockEnabled && (!hasPlayerAircraft || !hasRadar);
        }

        internal static bool ShouldSkipWeaponCameraTick(bool isMultiplayer, bool isMountedState, bool hasViewedMunition)
        {
            return isMultiplayer && isMountedState && !hasViewedMunition;
        }

        internal static bool ShouldBlockHotkey(bool isMultiplayer, bool blockHotkeys, int actionId)
        {
            // Native programmatic transitions (SetNewOwnship, OnOwnshipEjected,
            // StopPhotoMode) pass default(InputActionEventData) where actionId == 0.
            // Only block real Rewired player hotkeys (actionId != 0).
            return isMultiplayer && blockHotkeys && actionId != 0;
        }

        internal static bool ShouldBlockPadlockSwitch(bool isMultiplayer, bool hasPlayerAircraft, bool pilotsEjected, bool hasRadar)
        {
            return isMultiplayer && (!hasPlayerAircraft || pilotsEjected || !hasRadar);
        }

        internal static bool ShouldSkipOwnshipEjected(bool isMultiplayer, bool hasPilotProxy, bool hasPilotViewable)
        {
            return isMultiplayer && (!hasPilotProxy || !hasPilotViewable);
        }

        /// <summary>
        /// If native Photo Mode is open, exit it cleanly before switching to the
        /// map camera or attaching a respawned ownship — native SwitchToMapCamera
        /// and SwitchToCockpit silently return when IsPhotoModeActive is true.
        /// </summary>
        public static void EnsurePhotoModeStopped()
        {
            try
            {
                var cameras = FlightGame.Instance?.Cameras;
                if (cameras != null && cameras.IsPhotoModeActive)
                {
                    cameras.StopPhotoMode();
                    Log.Info(Tag, "Exited Photo Mode before camera/spawn transition");
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to stop Photo Mode cleanly: {ex.Message}");
            }
        }

        [HarmonyPatch(typeof(FalconCameraController), "UpdateCameraText")]
        [HarmonyPrefix]
        private static bool UpdateCameraTextPrefix(FalconCameraController __instance)
        {
            if (IsMultiplayerSession?.Invoke() != true) return true;
            var view = __instance.ViewTarget;
            if (view == null) return true;

            bool isMunition = view.ViewType == Falcon.ViewType.Munition;
            bool hasOwnship = isMunition && view.Munition != null && view.Munition.Ownship != null;
            bool hasTarget = !isMunition && view.Target != null;

            if (!ShouldSkipCameraText(true, isMunition, hasOwnship, hasTarget))
                return true;

            if (CameraTextField?.GetValue(__instance) is TextMeshProUGUI label && label != null)
                label.text = $"{__instance.ActiveType}: {view.name}";
            return false;
        }

        [HarmonyPatch(typeof(FalconCameraController), "Update")]
        [HarmonyPrefix]
        private static void UpdatePrefix(FalconCameraController __instance)
        {
            if (IsMultiplayerSession?.Invoke() != true) return;
            if (!(CockpitField?.GetValue(__instance) is FalconCockpitCamera cockpit) || cockpit == null) return;

            var player = __instance.PlayerAircraft;
            bool hasPlayer = player != null;
            bool hasRadar = hasPlayer && player.Radar != null;
            if (ShouldResetPadlock(true, cockpit.UsePadlockMode, hasPlayer, hasRadar))
                cockpit.UsePadlockMode = false;
        }

        [HarmonyPatch(typeof(FalconWeaponCamera), "FixedUpdate")]
        [HarmonyPrefix]
        private static bool WeaponCameraFixedUpdatePrefix(FalconWeaponCamera __instance)
        {
            if (IsMultiplayerSession?.Invoke() != true) return true;
            bool isMounted = false;
            if (WeaponStateField != null)
            {
                var stateObj = WeaponStateField.GetValue(__instance);
                isMounted = stateObj != null && Convert.ToInt32(stateObj) == 0; // WeaponCameraState.Mounted == 0
            }
            return !ShouldSkipWeaponCameraTick(true, isMounted, __instance.ViewedMunition != null);
        }

        [HarmonyPatch(typeof(FalconChaseCam), nameof(FalconChaseCam.SetChaseTarget), new[] { typeof(Falcon.Viewable) })]
        [HarmonyPrefix]
        private static bool SetChaseTargetPrefix(Falcon.Viewable viewable)
        {
            if (IsMultiplayerSession?.Invoke() != true) return true;
            if (viewable == null) return false;

            // Ejected PilotProxy viewables start disabled so Forward/Up/Position
            // are still zero when OnOwnshipEjected calls SetNewViewTarget ->
            // SetChaseTarget. Seed the native Viewable cache first so the camera
            // never snaps to world origin or logs zero LookRotation warnings.
            if (PlayerCameraSetup.NeedsInitialStats(viewable.Forward, viewable.Up))
            {
                viewable.UpdateStats(
                    viewable.transform.position,
                    viewable.Rigidbody != null ? viewable.Rigidbody.velocity : viewable.Velocity,
                    viewable.Acceleration,
                    viewable.G);
            }
            return true;
        }

        private static bool AllowCameraSwitchHotkey(InputActionEventData data)
        {
            return !ShouldBlockHotkey(
                IsMultiplayerSession?.Invoke() == true,
                BlockCameraSwitchHotkeys?.Invoke() == true,
                data.actionId);
        }

        [HarmonyPatch(typeof(FalconCameraController), "OnOwnshipEjected")]
        [HarmonyPrefix]
        private static bool OnOwnshipEjectedPrefix(Falcon.Vehicles.PilotProxy pilotProxy)
        {
            bool isMultiplayer = IsMultiplayerSession?.Invoke() == true;
            if (!isMultiplayer) return true;

            bool hasPilot = pilotProxy != null;
            bool hasViewable = hasPilot && pilotProxy.GetViewable() != null;
            if (ShouldSkipOwnshipEjected(true, hasPilot, hasViewable))
            {
                Log.Warning(Tag, "Skipping OnOwnshipEjected camera switch — ejected pilot viewable unavailable");
                return false;
            }

            // If Photo Mode was active during ejection, exit it first so native
            // SwitchToExternal(default) is not silently suppressed by IsPhotoModeActive.
            EnsurePhotoModeStopped();
            return true;
        }

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToCockpit", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToCockpitPrefix(InputActionEventData __0) => AllowCameraSwitchHotkey(__0);

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToPadlockCockpit", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToPadlockCockpitPrefix(FalconCameraController __instance, InputActionEventData __0)
        {
            if (!AllowCameraSwitchHotkey(__0)) return false;
            if (IsMultiplayerSession?.Invoke() != true) return true;

            var player = __instance.PlayerAircraft;
            bool hasPlayer = player != null;
            bool ejected = hasPlayer && player.ArePilotsEjected;
            bool hasRadar = hasPlayer && player.Radar != null;
            return !ShouldBlockPadlockSwitch(true, hasPlayer, ejected, hasRadar);
        }

        [HarmonyPatch(typeof(FalconCameraController), nameof(FalconCameraController.SwitchToFreeCamera), new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToFreeCameraPrefix(InputActionEventData __0) => AllowCameraSwitchHotkey(__0);

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToExternal", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToExternalPrefix(InputActionEventData __0) => AllowCameraSwitchHotkey(__0);

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToChase", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToChasePrefix(InputActionEventData __0) => AllowCameraSwitchHotkey(__0);

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToFlybyStatic", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToFlybyStaticPrefix(InputActionEventData __0) => AllowCameraSwitchHotkey(__0);

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToFlybyFollow", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToFlybyFollowPrefix(InputActionEventData __0) => AllowCameraSwitchHotkey(__0);

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToWeapon", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToWeaponPrefix(FalconCameraController __instance, InputActionEventData __0)
        {
            if (!AllowCameraSwitchHotkey(__0)) return false;
            if (IsMultiplayerSession?.Invoke() != true) return true;
            var view = __instance.ViewTarget;
            if (view != null && view.UniAircraft != null && view.UniAircraft.FireControl == null)
                return false;
            return true;
        }

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToVehicle", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToVehiclePrefix(InputActionEventData __0) => AllowCameraSwitchHotkey(__0);

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToVehicleBack", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToVehicleBackPrefix(InputActionEventData __0) => AllowCameraSwitchHotkey(__0);

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToAircraft", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToAircraftPrefix(InputActionEventData __0) => AllowCameraSwitchHotkey(__0);

        [HarmonyPatch(typeof(FalconCameraController), "SwitchToAircraftBack", new[] { typeof(InputActionEventData) })]
        [HarmonyPrefix]
        private static bool SwitchToAircraftBackPrefix(InputActionEventData __0) => AllowCameraSwitchHotkey(__0);
    }
}
