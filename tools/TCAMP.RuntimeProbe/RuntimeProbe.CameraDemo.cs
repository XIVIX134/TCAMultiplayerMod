using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Falcon;
using Falcon.Game2;
using Falcon.Game2.Cameras;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TMPro;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private static readonly FieldInfo ActionIdField =
            typeof(Rewired.InputActionEventData).GetField("actionId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo CamCockpitField =
            AccessTools.Field(typeof(FalconCameraController), "Cockpit");
        private static readonly FieldInfo CamTextField =
            AccessTools.Field(typeof(FalconCameraController), "CameraText");

        private bool _suppressRespawnRequests;

        private bool TrySuppressCameraDemoPacket(byte[] data)
        {
            if (!_suppressRespawnRequests || data == null || data.Length == 0) return false;
            return data[0] == (byte)TCAMultiplayer.Protocol.PacketType.RequestRespawn;
        }

        private object ExecuteCameraDemo(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            switch (op)
            {
                case "status":
                    return BuildCameraDemoState(session);

                case "suppress_respawn_requests":
                    _suppressRespawnRequests = (bool?)command["enabled"] ?? false;
                    return new { suppressed = _suppressRespawnRequests };

                case "dismiss_update_dialog":
                {
                    int dismissed = 0;
                    try
                    {
                        var updates = TCAMultiplayer.Updating.UpdateHost.Instance;
                        updates?.DismissAvailable();
                        var dialogs = Resources.FindObjectsOfTypeAll<Canvas>()
                            .Where(c => c != null && c.name == "TCAMP_ConfirmDialog" && c.gameObject.activeInHierarchy)
                            .ToArray();
                        foreach (var dlg in dialogs)
                        {
                            var btn = dlg.GetComponentsInChildren<UnityEngine.UI.Button>(true)
                                .FirstOrDefault(b => b != null && b.GetComponentInChildren<TextMeshProUGUI>(true)?.text?.IndexOf("NOT NOW", StringComparison.OrdinalIgnoreCase) >= 0);
                            if (btn != null) btn.onClick.Invoke();
                            else Object.Destroy(dlg.gameObject);
                            dismissed++;
                        }
                    }
                    catch { }
                    return new { dismissed };
                }

                case "hotkey":
                {
                    var cameras = FlightGame.Instance?.Cameras ?? throw new InvalidOperationException("No FalconCameraController");
                    string methodName = (string)command["method"] ?? throw new ArgumentException("Missing camera method");
                    int actionId = (int?)command["actionId"] ?? 13;
                    var method = AccessTools.Method(typeof(FalconCameraController), methodName, new[] { typeof(Rewired.InputActionEventData) })
                        ?? throw new MissingMethodException(typeof(FalconCameraController).FullName, methodName);
                    object boxed = default(Rewired.InputActionEventData);
                    ActionIdField?.SetValue(boxed, actionId);
                    string error = null;
                    try
                    {
                        method.Invoke(cameras, new[] { boxed });
                    }
                    catch (TargetInvocationException tie)
                    {
                        error = (tie.InnerException ?? tie).GetType().Name + ": " + (tie.InnerException ?? tie).Message;
                    }
                    catch (Exception ex)
                    {
                        error = ex.GetType().Name + ": " + ex.Message;
                    }
                    return new { invoked = methodName, actionId, error, state = BuildCameraDemoState(session) };
                }

                case "open_pause":
                {
                    if (_runner == null) throw new InvalidOperationException("No runner");
                    var method = AccessTools.Method(_runner.GetType(), "TryOpenPauseMenu");
                    method?.Invoke(_runner, null);
                    return BuildCameraDemoState(session);
                }

                case "start_photo":
                {
                    var cameras = FlightGame.Instance?.Cameras ?? throw new InvalidOperationException("No FalconCameraController");
                    if (!cameras.IsPhotoModeActive)
                        cameras.StartPhotoMode();
                    return BuildCameraDemoState(session);
                }

                case "stop_photo":
                {
                    var cameras = FlightGame.Instance?.Cameras ?? throw new InvalidOperationException("No FalconCameraController");
                    if (cameras.IsPhotoModeActive)
                        cameras.StopPhotoMode();
                    return BuildCameraDemoState(session);
                }

                case "click_respawn":
                {
                    if (_runner == null) throw new InvalidOperationException("No runner");
                    var mapMenu = Read(_runner, "_mapRespawnMenu");
                    bool invokedMapButton = false;
                    if (mapMenu != null)
                    {
                        bool showing = (bool)(AccessTools.Property(mapMenu.GetType(), "IsShowing")?.GetValue(mapMenu) ?? false);
                        if (showing)
                        {
                            AccessTools.Method(mapMenu.GetType(), "HandleTakeOffPressed")?.Invoke(mapMenu, null);
                            invokedMapButton = true;
                        }
                    }
                    bool allowFallback = (bool?)command["fallbackRequest"] ?? false;
                    if (!invokedMapButton && allowFallback)
                    {
                        var respawn = Read(_runner, "_respawnManager") as RespawnManager;
                        respawn?.RequestRespawn();
                    }
                    return new { invokedMapButton, state = BuildCameraDemoState(session) };
                }

                default:
                    throw new ArgumentException("Unknown camera_demo op: " + op);
            }
        }

        private object BuildCameraDemoState(GameSession session)
        {
            var flight = FlightGame.Instance;
            var cameras = flight?.Cameras;
            var cockpit = cameras != null ? CamCockpitField?.GetValue(cameras) as FalconCockpitCamera : null;
            var camLabel = cameras != null ? CamTextField?.GetValue(cameras) as TextMeshProUGUI : null;

            bool mapRespawnOpen = false;
            bool pauseMenuOpen = false;
            bool localAircraftAlive = false;
            uint lifeId = 0;
            string gameState = "Disconnected";
            if (_runner != null)
            {
                var mapMenu = Read(_runner, "_mapRespawnMenu");
                if (mapMenu != null)
                    mapRespawnOpen = (bool)(AccessTools.Property(mapMenu.GetType(), "IsShowing")?.GetValue(mapMenu) ?? false);
                var pauseField = Read(_runner, "_mpPauseMenuOpen");
                if (pauseField is bool pm) pauseMenuOpen = pm;
                var spawnMgr = Read(_runner, "_spawnManager") as SpawnManager;
                localAircraftAlive = spawnMgr?.LocalAircraft != null;
            }
            if (session != null)
            {
                gameState = session.StateMachine.CurrentState.ToString();
                var local = session.GetLocalPlayer();
                if (local != null) lifeId = local.LifeId;
            }

            // Count detached ejected PilotProxy objects currently alive in scene
            int detachedPilots = 0;
            try
            {
                var pilots = Object.FindObjectsByType<PilotProxy>(FindObjectsSortMode.None);
                for (int i = 0; i < pilots.Length; i++)
                {
                    if (pilots[i] != null && pilots[i].transform.parent == null)
                        detachedPilots++;
                }
            }
            catch { }

            string viewTargetName = null;
            try
            {
                if (cameras?.ViewTarget != null)
                    viewTargetName = cameras.ViewTarget.name;
            }
            catch { }

            string activeCam = cameras != null ? cameras.ActiveType.ToString() : "None";
            bool photoMode = cameras?.IsPhotoModeActive == true;
            bool padlock = cockpit != null && cockpit.UsePadlockMode;
            bool inputBlockedCam = flight?.PlayerInput?.IsInputBlockedFromCamera == true;
            bool inputBlockedGame = flight?.PlayerInput?.IsInputBlockedFromGame == true;
            string cameraText = camLabel != null ? camLabel.text : null;

            return new
            {
                activeCam,
                photoMode,
                padlock,
                mapRespawnOpen,
                pauseMenuOpen,
                inputBlockedCam,
                inputBlockedGame,
                localAircraftAlive,
                detachedPilots,
                zeroLookRot = _zeroLookRotationStackLogs,
                faultCount = _runtimeFaults.Values.Sum(),
                viewTargetName,
                cameraText,
                state = gameState,
                life = lifeId
            };
        }
    }
}
