using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using Falcon.UniversalAircraft;
using Falcon.Weapons;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Core;
using UnityEngine;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private GameSession _followupControlSession;
        private UniAircraft _followupControlAircraft;
        private Gun2 _followupControlGun;
        private uint _followupControlMatch, _followupControlLife, _followupControlEpoch;
        private double _followupControlStart, _followupControlDuration, _followupControlNextBurst;
        private float _followupControlBurstSeconds, _followupControlBurstEvery;
        private bool _followupControlsRunning, _followupControlBurstPending, _followupControlReleasePending;
        private string _followupControlWeapon, _followupControlStopReason = "never-started", _followupControlError;
        private long _followupControlTicks, _followupControlCalls;
        private long _followupControlStartedTicks, _followupControlStoppedTicks;
        private int _followupControlAmmoStart;
        private readonly List<object> _followupControlEvents = new List<object>();

        private object FollowupBulletControl(GameSession session)
        {
            if (!_silent || !Application.isBatchMode || session == null || !session.IsHost
                || session.StateMachine.CurrentState != GameState.InGame || UniAircraft.Player?.Target == null)
                throw new InvalidOperationException("Requires the isolated active native host");
            // A separate one-shot fault control, not the measured gun workload.
            // Use unchanged stock data with enough lifetime for strict native
            // corruption/readback checks. Never extend data or write ammo.
            var data = Falcon.GameDataBullets.GetByName("105mm NATO")
                ?? throw new InvalidOperationException("Stock long-lived control data absent");
            if (data.TimeToLive != 10 || data.ExplodeOnTimeout || data.ExplodeOnImpact)
                throw new InvalidOperationException("Stock control data differs");
            var aircraft = UniAircraft.Player;
            int ammo = aircraft.FireControl.Gun.Ammo;
            var bullet = Bullet2Manager.Instance.FireBullet(aircraft.Target, data, "Scoped native lifetime control",
                aircraft.transform.position + new Vector3(8000, 8000, 8000), Vector3.up * 600,
                Array.Empty<Collider>(), Array.Empty<Rigidbody>());
            var world = Read(_runner, "_world");
            var owners = Read(world, "_bulletOwners") as IDictionary;
            var body = bullet != null && owners != null && owners.Contains(bullet) ? owners[bullet] : null;
            ulong id = Convert.ToUInt64(Read(body, "Id") ?? 0UL);
            if (id == 0 || bullet == null || !bullet.IsActive) throw new InvalidOperationException("Normal production publication did not bind the native control bullet");
            var records = Read(Read(world, "World"), "Objects") as IDictionary;
            var record = records != null && records.Contains(id) ? records[id] : null;
            var canonicalMotion = ConsistencyDecode("WorldMotionState", Read(record, "Payload"));
            return new { id, data = data.Name, lifespan = bullet.Lifespan, sourceAmmoBefore = ammo,
                sourceAmmoAfter = aircraft.FireControl.Gun.Ammo, instance = bullet.GetInstanceID(),
                session = session.SessionId, match = session.MatchId,
                canonical = CTrRecord(record), canonicalMotion = CTrFields(canonicalMotion, "Lifetime", "Age", "Epoch", "Source", "Terminal"),
                boundary = "One synthetic native stock tank-shell launch in a separated sky lane; ordinary production publication. Not a player gun command or ammunition capacity measurement." };
        }

        private object FollowupControls(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            if (op == "start")
            {
                if (_followupControlsRunning) throw new InvalidOperationException("Controls already running");
                if (!_silent || !Application.isBatchMode || !_driveMotion || UniAircraft.Player == null
                    || session?.StateMachine.CurrentState != GameState.InGame)
                    throw new InvalidOperationException("Requires isolated scripted native owner motion in current flight");
                double duration = PerformanceNumber(command, "seconds", 75, 15, 180);
                float burst = (float)PerformanceNumber(command, "burstSeconds", .4, .1, 1);
                float every = (float)PerformanceNumber(command, "burstEverySeconds", 30, 10, 60);
                var gun = UniAircraft.Player.FireControl?.Gun;
                if (gun == null || !gun.UseAmmo || gun.IsFiring || _gunUntil >= 0)
                    throw new InvalidOperationException("Native ammo-consuming gun must be idle");
                _followupControlSession = session; _followupControlAircraft = UniAircraft.Player; _followupControlGun = gun;
                _followupControlMatch = session.MatchId; _followupControlLife = session.GetLocalPlayer().LifeId;
                _followupControlEpoch = session.GetLocalPlayer().LoadoutEpoch;
                _followupControlDuration = duration; _followupControlBurstSeconds = burst; _followupControlBurstEvery = every;
                _followupControlWeapon = (string)command["weapon"];
                _followupControlReleasePending = !string.IsNullOrEmpty(_followupControlWeapon);
                _followupControlStart = Time.unscaledTime; _followupControlNextBurst = _followupControlStart + 5;
                _followupControlBurstPending = false; _followupControlAmmoStart = gun.Ammo;
                _followupControlTicks = _followupControlCalls = 0; _followupControlEvents.Clear();
                _followupControlStartedTicks = Stopwatch.GetTimestamp(); _followupControlStoppedTicks = 0;
                _followupControlError = null; _followupControlStopReason = null; _followupControlsRunning = true;
            }
            else if (op == "stop") StopFollowupControls("command");
            else if (op == "report")
            {
                if (_followupControlsRunning) throw new InvalidOperationException("Stop controls before report");
                return new { status = FollowupControlsStatus(), events = _followupControlEvents.ToArray() };
            }
            else if (op != "status") throw new ArgumentException("Unknown followup_controls op");
            return FollowupControlsStatus();
        }

        private object FollowupControlsStatus() => new {
            running = _followupControlsRunning, startedAt = _followupControlStart, duration = _followupControlDuration,
            match = _followupControlMatch, life = _followupControlLife, epoch = _followupControlEpoch,
            weapon = _followupControlWeapon, burstSeconds = _followupControlBurstSeconds, burstEverySeconds = _followupControlBurstEvery,
            ammoBefore = _followupControlAmmoStart, ammoNow = _followupControlGun?.Ammo,
            useAmmo = _followupControlGun?.UseAmmo, isFiring = _followupControlGun?.IsFiring,
            stopReason = _followupControlStopReason, error = _followupControlError,
            driverTicks = _followupControlTicks, driverCalls = _followupControlCalls,
            startedTicks = _followupControlStartedTicks, stoppedTicks = _followupControlStoppedTicks,
            frequency = Stopwatch.Frequency, eventCount = _followupControlEvents.Count,
            boundary = "Finite scheduled native Gun2 firing intent and native FireControl.ReleaseWeapon. Native ammo/belt/authority unchanged; no synthetic FireBullet or refill." };

        private void TickFollowupControls()
        {
            if (!_followupControlsRunning) return;
            long started = Stopwatch.GetTimestamp();
            try
            {
                var session = Read(_runner, "_activeSession") as GameSession;
                var player = session?.GetLocalPlayer();
                if (!ReferenceEquals(session, _followupControlSession) || session.MatchId != _followupControlMatch
                    || player == null || player.LifeId != _followupControlLife || player.LoadoutEpoch != _followupControlEpoch
                    || session.StateMachine.CurrentState != GameState.InGame || _followupControlAircraft == null
                    || !ReferenceEquals(UniAircraft.Player, _followupControlAircraft) || !_driveMotion)
                { StopFollowupControls("scope-life-epoch-or-native-changed"); return; }
                if (!_followupControlGun.UseAmmo) { StopFollowupControls("native-ammo-policy-changed"); return; }
                double now = Time.unscaledTime;
                if (now - _followupControlStart >= _followupControlDuration) { StopFollowupControls("duration"); return; }
                if (_followupControlBurstPending && _gunUntil < 0)
                {
                    _followupControlEvents.Add(new { kind = "gun_released", at = now, frame = Time.frameCount,
                        ammo = _followupControlGun.Ammo, firing = _followupControlGun.IsFiring });
                    _followupControlBurstPending = false;
                }
                if (now >= _followupControlNextBurst)
                {
                    _followupControlNextBurst = now + _followupControlBurstEvery; // Never catch up missed bursts.
                    bool hasAmmo = _followupControlGun.HasAmmo();
                    _followupControlEvents.Add(new { kind = hasAmmo ? "gun_pressed" : "gun_empty", at = now,
                        frame = Time.frameCount, ammo = _followupControlGun.Ammo, seconds = _followupControlBurstSeconds });
                    if (hasAmmo) { _gunUntil = (float)now + _followupControlBurstSeconds; _followupControlBurstPending = true; }
                }
                if (_followupControlReleasePending && now - _followupControlStart >= 20)
                {
                    _followupControlReleasePending = false;
                    var control = _followupControlAircraft.FireControl;
                    control.SwitchToCombatMode();
                    for (int i = 0; i < 32 && control.GetActiveWeapon()?.Data?.Name != _followupControlWeapon; i++) control.SelectNextWeapon();
                    var selected = control.GetActiveWeapon();
                    if (selected?.Data?.Name != _followupControlWeapon) throw new InvalidOperationException("Selected native release weapon unavailable");
                    int before = control.GetSelectedLoadedWeaponCount(true);
                    control.ReleaseWeapon();
                    _followupControlEvents.Add(new { kind = "weapon_release", at = now, frame = Time.frameCount,
                        weapon = _followupControlWeapon, before, after = control.GetSelectedLoadedWeaponCount(true),
                        launched = selected != null && selected.IsLaunched });
                }
                if (_followupControlEvents.Count > 64) StopFollowupControls("event-capacity");
            }
            catch (Exception error)
            { _followupControlError = error.ToString(); StopFollowupControls("driver-error"); }
            finally { _followupControlTicks += Stopwatch.GetTimestamp() - started; _followupControlCalls++; }
        }

        private void StopFollowupControls(string reason)
        {
            if (!_followupControlsRunning) return;
            _followupControlsRunning = false; _followupControlStopReason = reason;
            _followupControlStoppedTicks = Stopwatch.GetTimestamp();
            _gunUntil = -1;
            if (_followupControlGun != null) _followupControlGun.IsFiring = false;
        }
    }
}
