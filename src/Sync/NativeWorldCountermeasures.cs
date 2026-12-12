using System;
using System.Collections.Generic;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using HarmonyLib;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Patches;
using TCAMultiplayer.Protocol;
using UnityEngine;
using Flare = Falcon.Targeting.Flare;
using Object = UnityEngine.Object;

namespace TCAMultiplayer.Sync
{
    internal sealed partial class NativeWorldReplication
    {
        private sealed class CountermeasureBody
        {
            internal Component Native;
            internal GameObject Root;
            internal WorldMotionState State;
            internal ulong Id;
            internal uint Life;
            internal bool Flare;
            internal double PredictedAt;
        }
        private readonly Dictionary<ulong, CountermeasureBody> _countermeasures = new Dictionary<ulong, CountermeasureBody>();
        private readonly Dictionary<Component, CountermeasureBody> _countermeasureBodies = new Dictionary<Component, CountermeasureBody>();
        private readonly Dictionary<uint, CountermeasureBody> _predictedCountermeasures = new Dictionary<uint, CountermeasureBody>();
        private readonly Dictionary<(ulong, uint, uint, bool), WeaponCadence> _cmCadence = new Dictionary<(ulong, uint, uint, bool), WeaponCadence>();
        private readonly List<uint> _expiredPredictions = new List<uint>();
        private CountermeasureLauncher _launchingCountermeasures;
        private ulong _launchingPeer;
        private WorldInput _launchingInput;
        private bool _materializingCountermeasure;
        private int _combatNativeDepth;
        private float _nextCombatCapture;
        private float _nextCountermeasureSync;

        private static readonly AccessTools.FieldRef<CountermeasureLauncher, int> FlareAmmo = AccessTools.FieldRefAccess<CountermeasureLauncher, int>("flareAmmo");
        private static readonly AccessTools.FieldRef<CountermeasureLauncher, int> ChaffAmmo = AccessTools.FieldRefAccess<CountermeasureLauncher, int>("chaffAmmo");
        private static readonly AccessTools.FieldRef<CountermeasureLauncher, float> LastFlare = AccessTools.FieldRefAccess<CountermeasureLauncher, float>("lastFlareLaunchTime");
        private static readonly AccessTools.FieldRef<CountermeasureLauncher, float> LastChaff = AccessTools.FieldRefAccess<CountermeasureLauncher, float>("lastChaffLaunchTime");
        private static readonly AccessTools.FieldRef<Flare, Vector3> FlareVelocity = AccessTools.FieldRefAccess<Flare, Vector3>("velocity");
        private static readonly AccessTools.FieldRef<Flare, float> FlareAge = AccessTools.FieldRefAccess<Flare, float>("timeSinceLaunch");
        private static readonly AccessTools.FieldRef<Chaff, Vector3> ChaffVelocity = AccessTools.FieldRefAccess<Chaff, Vector3>("velocity");
        private static readonly AccessTools.FieldRef<Chaff, float> ChaffAge = AccessTools.FieldRefAccess<Chaff, float>("timeSinceLaunch");
        private static readonly AccessTools.FieldRef<Flare, bool> FlareFired = AccessTools.FieldRefAccess<Flare, bool>("isFired");
        private static readonly AccessTools.FieldRef<Chaff, bool> ChaffFired = AccessTools.FieldRefAccess<Chaff, bool>("isFired");

        private void InitializeCombat()
        {
            WorldCombatPatch.Countermeasure = RequestCountermeasure;
            WorldCombatPatch.CountermeasureCreated = CaptureCountermeasure;
            _inputs.Rejected += OnCombatRejected;
            DamagePatch.WorldAuthority = ApplyNativeDamage;
            WorldCombatPatch.DetachPart = DetachNativePart;
            WorldCombatPatch.RemoteContact = IsRemotePlayerContact;
            WorldCombatPatch.AllowPlayerCombatHit = AllowPlayerCombatHit;
            WorldCombatPatch.RandomDamage = () => !Active || _session.IsHost;
            WorldCombatPatch.GameplaySettingsApplied = ApplyOnlineCombatSettings;
            WorldCombatPatch.AutomaticReload = AllowAutomaticReload;
            Falcon.Damage.Damageable.OnAnythingDestroyed += OnAuthoritativeDestruction;
            InitializeBullets();
            InitializeMunitions();
            InitializeMap();
        }

        private void ResetCombat()
        {
            ResetBullets();
            ResetMunitions();
            ResetMap();
            foreach (var body in _predictedCountermeasures.Values)
            {
                var root = body.Root != null ? body.Root : body.Native != null ? body.Native.gameObject : null;
                if (root != null) DestroyTransientAllocation(root);
            }
            foreach (var body in _countermeasures.Values)
            {
                var root = body.Root != null ? body.Root : body.Native != null ? body.Native.gameObject : null;
                if (root != null) DestroyTransientAllocation(root);
            }
            _countermeasures.Clear(); _countermeasureBodies.Clear(); _predictedCountermeasures.Clear(); _cmCadence.Clear();
            _materializingCountermeasure = false;
            _nextCountermeasureSync = 0f;
            _damageBodies.Clear(); _damageParts.Clear(); _damageWings.Clear();
            _reportedDeaths.Clear();
        }

        private void DisposeCombat()
        {
            DisposeBullets();
            DisposeMunitions();
            DisposeMap();
            WorldCombatPatch.Countermeasure = null;
            WorldCombatPatch.CountermeasureCreated = null;
            _inputs.Rejected -= OnCombatRejected;
            DamagePatch.WorldAuthority = null;
            WorldCombatPatch.DetachPart = null;
            WorldCombatPatch.RemoteContact = null;
            WorldCombatPatch.AllowPlayerCombatHit = null;
            WorldCombatPatch.RandomDamage = null;
            WorldCombatPatch.GameplaySettingsApplied = null; WorldCombatPatch.AutomaticReload = null;
            LocalDamageConfirmed = null;
            AuthoritativeDeath = null;
            Falcon.Damage.Damageable.OnAnythingDestroyed -= OnAuthoritativeDestruction;
        }

        private UniAircraft GetPlayerAircraft(ulong peer) => peer == _session.LocalPeerId ? _localAircraft() : _remotes.GetAircraft(peer);

        private bool RequestCountermeasure(CountermeasureLauncher launcher, bool flare)
        {
            if (!Active || _combatNativeDepth > 0) return true;
            var ownship = launcher.Ownship;
            if (ownship == null) return false;
            if (IsLocalNativeInputBlocked(ownship.Target)) return false;
            if (ownship != _localAircraft())
            {
                // Remote players deploy only through their commands. Native host AI still owns its launcher.
                if (_remotes.IsRemoteTarget(ownship.Target) || !_session.IsHost) return false;
                PerformCountermeasure(launcher, 0, null, flare);
                return false;
            }
            int ammo = flare ? launcher.GetFlareCount() : launcher.GetChaffAmmo();
            if (!_inputs.HasClock || RearmPending || (launcher.UseAmmo && ammo <= 0)) return false;
            float last = flare ? LastFlare(launcher) : LastChaff(launcher);
            if (Time.time - last < launcher.FireDelay * .9f) return false;
            // Advance the local native timer even while confirmation is in flight.
            if (flare) LastFlare(launcher) = Time.time; else LastChaff(launcher) = Time.time;
            uint sequence = _inputs.Submit(WorldInputKind.Countermeasure, new[] { (byte)(flare ? 1 : 2) });
            if (!_session.IsHost && sequence != 0)
            {
                var player = _session.GetLocalPlayer();
                var body = PredictCountermeasure(launcher, flare);
                body.State.Request = sequence; body.State.Epoch = player.LoadoutEpoch;
                body.Life = player.LifeId; body.PredictedAt = _inputs.HostTime;
                _predictedCountermeasures[sequence] = body;
                if (launcher.UseAmmo)
                { if (flare) FlareAmmo(launcher)--; else ChaffAmmo(launcher)--; }
            }
            return false;
        }

        private void AcceptCountermeasure(ulong peer, WorldInput input)
        {
            if (input.Payload.Length != 1 || (input.Payload[0] != 1 && input.Payload[0] != 2))
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            bool flare = input.Payload[0] == 1;
            var launcher = GetPlayerAircraft(peer)?.Countermeasures;
            if (launcher == null) { _inputs.Reject(peer, input, WorldInputRejection.NotReady); return; }
            if (launcher.UseAmmo && (flare ? launcher.GetFlareCount() : launcher.GetChaffAmmo()) <= 0)
            { _inputs.Reject(peer, input, WorldInputRejection.NoAmmo); return; }
            var key = (peer, input.Life, input.LoadoutEpoch, flare);
            if (!_cmCadence.TryGetValue(key, out var cadence)) _cmCadence[key] = cadence = new WeaponCadence();
            if (!cadence.TryTake(input.HostTime, _inputs.HostTime, Math.Max(.01, launcher.FireDelay)))
            { _inputs.Reject(peer, input, WorldInputRejection.Invalid); return; }
            try { PerformCountermeasure(launcher, peer, input, flare); }
            catch (Exception ex)
            {
                Core.Log.Warning("WORLD-COMBAT", "Countermeasure failed: " + ex.Message);
                _inputs.Reject(peer, input, WorldInputRejection.NativeFailure);
            }
        }

        private void PerformCountermeasure(CountermeasureLauncher launcher, ulong peer, WorldInput input, bool flare)
        {
            _launchingCountermeasures = launcher; _launchingPeer = peer; _launchingInput = input;
            _combatNativeDepth++;
            try { if (flare) launcher.FireFlare(); else launcher.FireChaff(); }
            finally { _combatNativeDepth--; _launchingCountermeasures = null; _launchingInput = null; }
        }

        private void CaptureCountermeasure(Component native, Vector3 velocity)
        {
            if (!Active || !_session.IsHost || _materializingCountermeasure || native == null
                || _countermeasureBodies.ContainsKey(native)) return;
            bool hasLauncher = _launchingCountermeasures != null;
            ulong source = hasLauncher ? ResolveTargetId(_launchingCountermeasures.Ownship?.Target) : 0;
            ulong owner = hasLauncher ? _launchingPeer : 0;
            uint life = hasLauncher ? (_launchingInput?.Life ?? 0) : 0;
            var body = new CountermeasureBody { Native = native, Root = native.gameObject, Flare = native is Flare,
                State = new WorldMotionState { Source = source,
                    Request = hasLauncher ? (_launchingInput?.Sequence ?? 0) : 0,
                    Epoch = hasLauncher ? (_launchingInput?.LoadoutEpoch ?? 0) : 0 } };
            CaptureCountermeasureMotion(body);
            var record = World.Create(WorldObjectKind.Countermeasure, owner, life,
                body.Flare ? "flare" : "chaff", body.State.Serialize());
            body.Id = record.Id;
            _countermeasures[record.Id] = body;
            _countermeasureBodies[native] = body;
        }

        private CountermeasureBody PredictCountermeasure(CountermeasureLauncher launcher, bool flare)
        {
            var ownship = launcher.Ownship;
            Vector3 position = ownship.transform.position;
            Vector3 velocity = ownship.Rigidbody.velocity - ownship.transform.up * launcher.LaunchSpeed;
            var state = new WorldMotionState { Vx = velocity.x, Vy = velocity.y, Vz = velocity.z, Lifetime = 15 };
            _origin.LocalToAbsolute(position, out state.X, out state.Y, out state.Z);
            var native = CreateCountermeasure(flare, state);
            return new CountermeasureBody { Flare = flare, State = state, Native = native, Root = native != null ? native.gameObject : null };
        }

        private Component CreateCountermeasure(bool flare, WorldMotionState state)
        {
            var position = _origin.AbsoluteToLocal(state.X, state.Y, state.Z);
            var velocity = new Vector3(state.Vx, state.Vy, state.Vz);
            Component allocation = null;
            _materializingCountermeasure = true;
            try
            {
                if (flare)
                {
                    var prefab = Resources.Load<Flare>("Countermeasures/_CMFlare");
                    if (prefab == null) return null;
                    var body = Object.Instantiate(prefab); allocation = body;
                    body.transform.position = position; body.TimeToLive = state.Lifetime;
                    body.FireFlare(velocity); FlareAge(body) = state.Age;
                }
                else
                {
                    var prefab = Resources.Load<Chaff>("Countermeasures/_CMChaff");
                    if (prefab == null) return null;
                    var body = Object.Instantiate(prefab); allocation = body;
                    body.transform.position = position; body.TimeToLive = state.Lifetime;
                    body.FireChaff(velocity); ChaffAge(body) = state.Age;
                }
                if (!CountermeasureMatches(allocation, flare, state)) return null;
                var created = allocation; allocation = null; return created;
            }
            finally
            {
                _materializingCountermeasure = false;
                if (allocation != null) DestroyTransientAllocation(allocation.gameObject);
            }
        }

        private static bool CountermeasureMatches(Component native, bool isFlare, WorldMotionState state)
        {
            if (native == null || !native.gameObject.activeInHierarchy || !FiniteTransient(native.transform.position)) return false;
            if (isFlare)
                return native is Flare flare && flare.enabled && FlareFired(flare) && flare.TimeToLive == state.Lifetime
                    && FiniteTransient(FlareVelocity(flare)) && FiniteTransient(FlareAge(flare))
                    && FlareAge(flare) >= 0 && FlareAge(flare) < state.Lifetime;
            return native is Chaff chaff && chaff.enabled && ChaffFired(chaff) && chaff.TimeToLive == state.Lifetime
                && FiniteTransient(ChaffVelocity(chaff)) && FiniteTransient(ChaffAge(chaff))
                && ChaffAge(chaff) >= 0 && ChaffAge(chaff) < state.Lifetime;
        }

        private void CaptureCountermeasureMotion(CountermeasureBody body)
        {
            var state = body.State;
            _origin.LocalToAbsolute(body.Native.transform.position, out state.X, out state.Y, out state.Z);
            Vector3 velocity;
            if (body.Native is Flare flare)
            { velocity = FlareVelocity(flare); state.Age = FlareAge(flare); state.Lifetime = flare.TimeToLive; }
            else
            { var chaff = (Chaff)body.Native; velocity = ChaffVelocity(chaff); state.Age = ChaffAge(chaff); state.Lifetime = chaff.TimeToLive; }
            state.Vx = velocity.x; state.Vy = velocity.y; state.Vz = velocity.z;
        }

        private bool ApplyCountermeasure(View view)
        {
            var record = view.Record;
            var state = WorldMotionState.Deserialize(record.Payload);
            if (state == null || (record.Archetype != "flare" && record.Archetype != "chaff")) return false;
            if (!_inputs.HasClock)
            {
                if (state.Terminal != 0 && !RetireCountermeasureView(view)) return false;
                return DeferNativeApplication(view);
            }
            if (record.Owner == _session.LocalPeerId && state.Request != 0
                && _predictedCountermeasures.TryGetValue(state.Request, out var predicted)
                && predicted.Life == record.Life && predicted.State.Epoch == state.Epoch)
            {
                if (view.Native == null)
                {
                    view.Native = predicted.Native; predicted.Id = record.Id;
                    _countermeasures[record.Id] = predicted;
                }
                else if (!ReferenceEquals(view.Native, predicted.Native))
                {
                    var root = predicted.Root != null ? predicted.Root : predicted.Native != null ? predicted.Native.gameObject : null;
                    if (root != null) DestroyTransientAllocation(root);
                }
                _predictedCountermeasures.Remove(state.Request);
            }
            float age = state.Age + (float)Math.Max(0, _inputs.HostTime - record.CapturedAt);
            if (state.Terminal != 0 || age >= state.Lifetime)
            {
                return RetireCountermeasureView(view);
            }
            bool isFlare = record.Archetype == "flare";
            if (view.Native == null && _countermeasures.TryGetValue(record.Id, out var tracked) && tracked.Native != null)
            { MarkNativeMismatch(view); view.Native = tracked.Native; }
            bool owns = _countermeasures.TryGetValue(record.Id, out var body) && ReferenceEquals(body.Native, view.Native);
            if (view.Native == null || !owns || (isFlare ? !(view.Native is Flare f) || !FlareFired(f)
                : !(view.Native is Chaff c) || !ChaffFired(c)))
            { MarkNativeMismatch(view); if (!RetireCountermeasureView(view)) return false; }
            bool matches = CountermeasureMatches(view.Native, isFlare, state);
            if (matches && view.AppliedVersion == record.Version) return true;
            if (!matches) MarkNativeMismatch(view);
            state.Age = age;
            if (view.Native == null)
            {
                if (isFlare ? Resources.Load<Flare>("Countermeasures/_CMFlare") == null
                    : Resources.Load<Chaff>("Countermeasures/_CMChaff") == null) return DeferNativeApplication(view);
                view.Native = CreateCountermeasure(isFlare, state);
                if (view.Native == null) return false;
                _countermeasures[record.Id] = new CountermeasureBody { Native = view.Native, Root = view.Native.gameObject, Id = record.Id,
                    Life = record.Life, State = state, Flare = isFlare };
            }
            var velocity = new Vector3(state.Vx, state.Vy, state.Vz);
            // Compensate one-way latency when positioning/updating the native countermeasure
            // so flares/chaff stay aligned with the releasing jet instead of snapping behind.
            float elapsed = Mathf.Clamp((float)Math.Max(0.0, _inputs.HostTime - record.CapturedAt), 0f, 0.6f);
            Vector3 compPos = _origin.AbsoluteToLocal(state.X, state.Y, state.Z) + velocity * elapsed;
            view.Native.gameObject.SetActive(true);
            view.Native.transform.position = compPos;
            if (view.Native is Flare flare)
            { flare.enabled = true; flare.TimeToLive = state.Lifetime; FlareVelocity(flare) = velocity; FlareAge(flare) = age; }
            else
            { var chaff = (Chaff)view.Native; chaff.enabled = true; chaff.TimeToLive = state.Lifetime; ChaffVelocity(chaff) = velocity; ChaffAge(chaff) = age; }
            if (!CountermeasureMatches(view.Native, isFlare, state)) return false;
            view.AppliedVersion = record.Version;
            return true;
        }

        private bool RetireCountermeasureView(View view)
        {
            if (_countermeasures.TryGetValue(view.Record.Id, out var body))
            {
                var root = body.Root != null ? body.Root : body.Native != null ? body.Native.gameObject : null;
                if (root != null)
                {
                    DestroyTransientAllocation(root);
                    if (root != null && root.activeInHierarchy) return false;
                }
                if (!ReferenceEquals(body.Native, null))
                    _countermeasureBodies.Remove(body.Native);
                _countermeasures.Remove(view.Record.Id);
            }
            view.Native = null; return true;
        }

        private void UpdateCombat()
        {
            UpdateMap();
            UpdateBullets();
            if (_session.IsHost && Time.unscaledTime >= _nextCombatCapture)
            {
                _nextCombatCapture = Time.unscaledTime + .1f;
                CaptureDamage();
                UpdateMunitions();
                _scratch.Clear();
                bool syncCountermeasures = Time.unscaledTime >= _nextCountermeasureSync;
                if (syncCountermeasures) _nextCountermeasureSync = Time.unscaledTime + .5f;
                foreach (var pair in _countermeasures)
                {
                    if (pair.Value.Native == null) { _scratch.Add(pair.Key); continue; }
                    if (!syncCountermeasures) continue;
                    CaptureCountermeasureMotion(pair.Value);
                    World.Update(pair.Key, pair.Value.State.Serialize());
                }
                foreach (ulong id in _scratch)
                {
                    if (_countermeasures.TryGetValue(id, out var expired) && !ReferenceEquals(expired.Native, null))
                        _countermeasureBodies.Remove(expired.Native);
                    World.Remove(Scope, id);
                    _countermeasures.Remove(id);
                }
            }
            if (!_session.IsHost)
            {
                UpdateMunitions();
                _expiredPredictions.Clear();
                foreach (var pair in _predictedCountermeasures)
                    if (_inputs.HostTime - pair.Value.PredictedAt > 2 || pair.Value.Life != _session.GetLocalPlayer()?.LifeId
                        || pair.Value.State.Epoch != _session.GetLocalPlayer()?.LoadoutEpoch)
                        _expiredPredictions.Add(pair.Key);
                foreach (uint key in _expiredPredictions) RemoveCountermeasurePrediction(key);
            }
        }

        private void OnCombatRejected(WorldInputResult result)
        {
            if (result.Kind == WorldInputKind.Countermeasure) RemoveCountermeasurePrediction(result.Sequence);
            if (result.Kind == WorldInputKind.GunShot) RejectPredictedBullet(result.Sequence);
            if (result.Kind == WorldInputKind.MunitionRelease) RejectPredictedMunition(result.Sequence);
            if (result.Kind == WorldInputKind.Rearm && result.Sequence == _pendingRearm) _pendingRearm = 0;
            if (result.Kind == WorldInputKind.AirfieldRepair) HandleAirfieldRepairRejected(result);
        }

        private void RemoveCountermeasurePrediction(uint sequence)
        {
            if (!_predictedCountermeasures.TryGetValue(sequence, out var body)) return;
            var root = body.Root != null ? body.Root : body.Native != null ? body.Native.gameObject : null;
            if (root != null) DestroyTransientAllocation(root);
            _predictedCountermeasures.Remove(sequence);
        }

        private void CaptureAmmo(ulong peer, WorldActorState state)
        {
            if (IsNativeActorRestoring(peer)) return;
            var aircraft = GetPlayerAircraft(peer);
            if (ReferenceEquals(aircraft, null) || aircraft == null) return;
            ApplyOnlineAmmoLimits(aircraft);
            state.GunAmmo = aircraft.FireControl?.Gun?.Ammo ?? -1;
            state.Flares = aircraft.Countermeasures?.GetFlareCount() ?? -1;
            state.Chaff = aircraft.Countermeasures?.GetChaffAmmo() ?? -1;
            state.Stores = CaptureStores(peer);
            state.RadarActive = aircraft.Radar?.IsActive == true;
            state.RadarTarget = ResolveTargetId(aircraft.Radar?.LockedTarget);
            CaptureAmmoBelt(peer, state);
        }

    }
}
