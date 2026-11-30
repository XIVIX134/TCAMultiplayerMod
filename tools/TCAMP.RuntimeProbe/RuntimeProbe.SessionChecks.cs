using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Falcon;
using Falcon.Damage;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.UI;
using UnityEngine;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private readonly List<object> _cameraAttachments = new List<object>();
        private readonly List<object> _zeroVelocityMunitions = new List<object>();
        private int _zeroVelocityObservationErrors;
        private static GameObject _gearWatchModel;
        private static readonly List<object> _gearPhysicalizations = new List<object>();

        private void InitializeSessionChecks()
        {
            // Test-copy diagnostics only; no camera or physics return value changes.
            Application.SetStackTraceLogType(LogType.Error, StackTraceLogType.Full);
            Application.SetStackTraceLogType(LogType.Warning, StackTraceLogType.Full);
            _harmony.Patch(AccessTools.Method(typeof(Falcon.Stores.Munition), "FixedUpdate"),
                prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(ObserveZeroVelocityMunition)));
            _harmony.Patch(AccessTools.Method(typeof(Falcon.Game2.Cameras.FalconChaseCam), "SetChaseTarget"),
                prefix: new HarmonyMethod(typeof(RuntimeProbe), nameof(ObserveCameraTarget)));
            _harmony.Patch(AccessTools.Method(typeof(Falcon.Utilities.Debris), "SeparateAndPhysicalize",
                new[] { typeof(GameObject), typeof(Rigidbody), typeof(Falcon.Utilities.Debris.Effect),
                    typeof(float), typeof(float), typeof(float) }),
                postfix: new HarmonyMethod(typeof(RuntimeProbe), nameof(ObserveGearPhysicalization)));
        }

        private static void ObserveZeroVelocityMunition(Falcon.Stores.Munition __instance)
        {
            // Passive diagnostic. The verified native FixedUpdate passes this
            // unchanged velocity to Quaternion.LookRotation before integrating it.
            // Keep the native call/return values and all physics unchanged.
            var probe = _active;
            if (probe == null || probe._zeroVelocityMunitions.Count >= 64 || __instance == null || !__instance.IsLaunched) return;
            try
            {
            var velocity = __instance.GetVelocity();
            if (velocity.sqrMagnitude != 0) return;
            probe._zeroVelocityMunitions.Add(new { frame = Time.frameCount, unscaledTime = Time.unscaledTime,
                instance = __instance.GetInstanceID(), type = __instance.Data?.Name,
                secondsSinceLaunch = __instance.SecondsSinceLaunch, velocity = new[] { velocity.x, velocity.y, velocity.z },
                nativeMethod = "Falcon.Stores.Munition.FixedUpdate", boundary = "Observation only; original native method still executes" });
            System.IO.File.WriteAllText(System.IO.Path.Combine(probe._directory, "native-zero-velocity-munitions.json"),
                Newtonsoft.Json.JsonConvert.SerializeObject(new { observerErrors = probe._zeroVelocityObservationErrors,
                    observations = probe._zeroVelocityMunitions }, Newtonsoft.Json.Formatting.Indented));
            }
            catch { probe._zeroVelocityObservationErrors++; }
        }

        private object ConnectionSetup()
        {
            var connection = Read(_runner, "_connection") as ConnectionManager;
            return new { ready = connection != null, steamReady = Steamworks.SteamClient.IsValid,
                transport = connection?.Transport?.GetType().Name,
                session = connection?.Session?.SessionId, state = connection?.Session?.StateMachine.CurrentState.ToString(),
                status = connection?.StatusMessage, menuStatus = Read(Read(_runner, "_menu"), "_statusMessage") };
        }

        private object ManualConnection(JObject command)
        {
            var connection = Read(_runner, "_connection") as ConnectionManager;
            var menu = Read(_runner, "_menu") as MultiplayerMenu;
            if (connection == null || menu == null || connection.HasSession)
                throw new InvalidOperationException("Manual connection requires the existing idle menu/connection manager");
            if (!menu.IsVisible) menu.ToggleMenu();
            string action = (string)command["mode"];
            if (action != "host" && action != "join") throw new ArgumentException("Use host or join");
            string port = ((int?)command["port"] ?? 17843).ToString();
            typeof(MultiplayerMenu).GetField("_transportIdx", Members).SetValue(menu, 0);
            typeof(MultiplayerMenu).GetField("_hostName", Members).SetValue(menu, "Session repair verification");
            typeof(MultiplayerMenu).GetField("_hostPort", Members).SetValue(menu, port);
            typeof(MultiplayerMenu).GetField("_connectIP", Members).SetValue(menu, "127.0.0.1");
            typeof(MultiplayerMenu).GetField("_connectPort", Members).SetValue(menu, port);
            // Invoke the actual button handler. Transport startup/admission is not simulated.
            AccessTools.Method(typeof(MultiplayerMenu), action == "host" ? "StartHost" : "StartJoin").Invoke(menu, null);
            return ConnectionSetup();
        }

        private static int NativeId(object value)
            => value is UnityEngine.Object native && native != null ? native.GetInstanceID() : 0;

        private static object ViewDiagnostics(Viewable view)
        {
            if (view == null) return null;
            return new { id = view.GetInstanceID(), name = view.name,
                position = Coordinates(view.Position), forward = Coordinates(view.Forward), up = Coordinates(view.Up),
                velocity = Coordinates(view.Velocity), acceleration = Coordinates(view.Acceleration), g = view.G,
                transformForward = Coordinates(view.transform.forward), transformUp = Coordinates(view.transform.up),
                transformPosition = Coordinates(view.transform.position) };
        }

        private static void ObserveCameraTarget(Viewable __0)
        {
            if (_active == null || _active._cameraAttachments.Count >= 128) return;
            var aircraft = __0 != null ? __0.GetComponent<UniAircraft>() : null;
            _active._cameraAttachments.Add(new { frame = Time.frameCount, at = Time.realtimeSinceStartup,
                aircraft = NativeId(aircraft), localAircraft = NativeId(UniAircraft.Player),
                type = aircraft?.Data?.Name, view = ViewDiagnostics(__0) });
        }

        private object CameraDiagnostics()
        {
            var flight = Falcon.Game2.FlightGame.Instance;
            var cameras = Read(flight, "Cameras");
            var chase = Read(cameras, "Chase");
            var cockpit = Read(cameras, "Cockpit");
            return new { attachments = _cameraAttachments.ToArray(), playerAircraft = NativeId(UniAircraft.Player),
                flightPlayer = NativeId(Read(flight, "PlayerAircraft")), ownship = NativeId(Read(cameras, "Ownship")),
                viewTarget = NativeId(Read(cameras, "ViewTarget")), chaseTarget = NativeId(Read(chase, "ChaseTarget")),
                cockpitOwnship = NativeId(Read(cockpit, "Ownship")),
                view = ViewDiagnostics(UniAircraft.Player?.Viewable) };
        }

        private static object GearModelState(GameObject model)
        {
            var body = model.GetComponent<Rigidbody>();
            return new {
                id = model.GetInstanceID(), name = model.name, layer = model.layer,
                debrisLayer = Falcon.Constants.LayerIDs.Debris.ID, detached = model.transform.parent == null,
                bodies = model.GetComponents<Rigidbody>().Select(b => b.GetInstanceID()).ToArray(),
                cleanup = model.GetComponents<Falcon.Effects.DebrisPart>().Select(p => new {
                    id = p.GetInstanceID(), ttl = p.TimeToLive,
                    trail = p.Trail != null ? p.Trail.GetInstanceID() : 0 }).ToArray(),
                rootColliders = model.GetComponents<Collider>().Select(c => c.GetInstanceID()).OrderBy(i => i).ToArray(),
                colliders = model.GetComponentsInChildren<Collider>(true).Select(c => c.GetInstanceID()).OrderBy(i => i).ToArray(),
                trails = model.GetComponentsInChildren<Falcon.Effects.FalconTrail>(true).Select(t => t.GetInstanceID()).OrderBy(i => i).ToArray(),
                velocity = body != null ? Coordinates(body.velocity) : null,
                angularVelocity = body != null ? Coordinates(body.angularVelocity) : null,
                mass = body != null ? (float?)body.mass : null,
                drag = body != null ? (float?)body.drag : null,
                kinematic = body != null ? (bool?)body.isKinematic : null,
                constraints = body != null ? body.constraints.ToString() : null
            };
        }

        private static void ObserveGearPhysicalization(GameObject debris, Rigidbody parent,
            Falcon.Utilities.Debris.Effect effect, float drag, float maxSpeed, float maxAngularSpeed, Rigidbody __result)
        {
            if (_gearWatchModel == null || debris != _gearWatchModel) return;
            _gearPhysicalizations.Add(new {
                frame = Time.frameCount, effect = effect.ToString(), requestedDrag = drag, maxSpeed, maxAngularSpeed,
                result = __result != null ? __result.GetInstanceID() : 0,
                parentMass = parent.mass, parentVelocity = Coordinates(parent.velocity), state = GearModelState(debris)
            });
        }

        private object DestroyObservedGear(GameSession session, JObject command)
        {
            if (!session.IsHost) throw new InvalidOperationException("Observed canonical gear damage runs on the host only");
            var aircraft = Aircraft(session, (ulong?)command["peer"] ?? session.LocalPeerId);
            if (aircraft == null) throw new InvalidOperationException("Aircraft absent");
            string partName = (string)command["part"] ?? "GearBackR";
            string wheelName = (string)command["wheel"] ?? "MainWheelR";
            var wing = aircraft.GetComponentsInChildren<WingDamage>(true).Single(w => w.name == partName);
            var wheel = aircraft.GetComponentsInChildren<FreeWheel>(true).Single(w => w.name == wheelName);
            var model = wing.WingModel;
            if (model == null || Read(wing, "rigid") == null || Read(wing, "ownShip") == null)
                throw new InvalidOperationException("Native wing Start has not bound its model/rigidbody/aircraft");
            var collateral = ((IEnumerable<GameObject>)Read(wheel, "collateralWhenDestroyed")).ToArray();
            var damage = wing.GetComponent<Damageable>();
            var before = GearModelState(model);
            int beforeHp = aircraft.Damage.HitPoints;
            bool shared = collateral.Any(c => c == model);
            _gearPhysicalizations.Clear(); _gearWatchModel = model;
            try
            {
                wing.DestroyWingWithDamage();
                return new {
                    part = partName, wheel = wheelName, shared, before, after = GearModelState(model),
                    events = _gearPhysicalizations.ToArray(), beforeHp, afterHp = aircraft.Damage.HitPoints,
                    partHp = damage.HitPoints, partDestroyed = damage.IsDestroyed, wheelEnabled = wheel.enabled,
                    wheelStillRegistered = ((IEnumerable<FreeWheel>)Read(aircraft.LandingGear, "wheels")).Any(w => w == wheel)
                };
            }
            finally { _gearWatchModel = null; }
        }
    }
}
