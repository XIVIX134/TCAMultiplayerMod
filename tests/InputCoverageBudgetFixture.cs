// Standalone only: production logic is copied/extracted by the companion script.
// No NUnit project changes, Unity/game DLLs, native process, or game-copy writes.
#if INPUT_COVERAGE_BUDGET_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Falcon;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using Falcon.Weapons;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;

internal static class InputCoverageBudgetFixture
{
    private static int _failed, _passed;
    internal static void Equal<T>(T expected, T actual, string detail)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception(detail + ": expected=" + expected + " actual=" + actual); }
    internal static void Check(bool value, string detail) { if (!value) throw new Exception(detail); }
    private static void Run(string name, Action test)
    {
        try { test(); _passed++; Console.WriteLine("PASS " + name); }
        catch (Exception error) { _failed++; Console.WriteLine("FAIL " + name + " | " + error.Message); }
    }
    private static IEnumerable<WorldInputKind> Budgets => new[] { WorldInputKind.GunShot, WorldInputKind.Countermeasure, WorldInputKind.MunitionRelease };
    public static int Main()
    {
        foreach (var kind in Budgets)
        {
            var captured = kind;
            Run(kind + "/request2-before1", () => Reordered(captured));
            Run(kind + "/missing1-stopped-firing-expiry", () => Missing(captured));
            Run(kind + "/gate-refusal1", () => Refusal(captured));
            Run(kind + "/handler-refusal1", () => HandlerRefusal(captured));
            Run(kind + "/reverse-confirmations", () => Reverse(captured));
            Run(kind + "/rearm-continues-life-sequence", () => Rearm(captured));
            Run(kind + "/process-return-high-prefix-no-transients", () => ReturnWithoutTransients(captured));
            Run(kind + "/stale-life-and-epoch", () => Stale(captured));
        }
        Run("munition/process-return-old-active-identity", ReturnWithOldMunition);
        Run("munition/exact-confirmation-match", ExactPrediction);
        Run("return/reset-peer-keeps-weapon-history", ResetPeerHistory);
        Run("return/seal-preserves-missing-native-budget", SealMissingNative);
        Run("publication/finally-after-native-failure", HandlerException);
        Console.WriteLine("TOTAL passed=" + _passed + " failed=" + _failed);
        return _failed == 0 ? 0 : 1;
    }
    private static void Reordered(WorldInputKind kind)
    {
        var p = new Pair(); p.Client.Predict(kind); p.Client.Predict(kind);
        p.Deliver(2, kind); var intermediate = p.Host.ActorRecord;
        p.Client.ReceiveActor(intermediate); p.Confirm(kind, 2);
        int before = p.Client.Budget(kind);
        bool systems = p.Client.Systems(), ammo = p.Client.Ammo(), stores = p.Client.Stores();
        Console.WriteLine("MEASURE " + kind + " 2-before1 prefix=" + Prefix(p.Client.Actor, kind)
            + " native=" + before + "->" + p.Client.Budget(kind) + " systems/ammo/stores=" + systems + "/" + ammo + "/" + stores);
        Equal(8, p.Client.Budget(kind), "incomplete prefix must not refund either prediction");
        Equal(false, systems || ammo || stores, "all three real native budget boundaries defer");
        Equal(0u, Prefix(p.Client.Actor, kind), "completed higher request is not a terminal prefix");
        p.Deliver(1, kind); p.Client.ReceiveActor(p.Host.ActorRecord); p.Confirm(kind, 1);
        Check(p.Client.Systems(), "closed contiguous prefix applies"); Equal(8, p.Client.Budget(kind), "two accepted native consumes");
        Equal(2u, Prefix(p.Client.Actor, kind), "prefix cannot regress to last arrival 1");
        long accepted = p.Host.Inputs.AcceptedInputs; p.Deliver(1, kind);
        Equal(accepted, p.Host.Inputs.AcceptedInputs, "duplicate cannot consume again");
        Equal(8, p.Host.Budget(kind), "host consumed exactly twice");
    }
    private static void Missing(WorldInputKind kind)
    {
        var p = new Pair(); p.Client.Predict(kind); p.Client.Predict(kind); p.Deliver(2, kind);
        int publications = p.Host.States.Sent.Count;
        p.Clock.Now = 11.149; p.Host.Inputs.Update();
        uint early = Prefix(p.Host.Actor, kind);
        p.Clock.Now = 11.151; p.Host.Inputs.Update();
        uint sealedPrefix = Prefix(p.Host.Actor, kind);
        int expiryPublications = p.Host.States.Sent.Count - publications;
        p.Client.ReceiveActor(p.Host.ActorRecord); p.Confirm(kind, 2);
        bool ready = p.Client.Systems(); int budget = p.Client.Budget(kind);
        // Fresh timestamp deliberately isolates sequence sealing from age rejection.
        var late = p.Request(1, kind); late.HostTime = p.Clock.Now;
        long accepted = p.Host.Inputs.AcceptedInputs; p.HostConnection.Deliver(2, WorldCodec.Input(late));
        Console.WriteLine("MEASURE " + kind + " expiry early=" + early + " sealed=" + sealedPrefix
            + " expiry-publications=" + expiryPublications + " late-accepted=" + (p.Host.Inputs.AcceptedInputs - accepted));
        Equal(0u, early, "hole remains open until full admissible age and skew pass");
        Equal(2u, sealedPrefix, "host update seals stopped stream without another command");
        Equal(1, expiryPublications, "expiry publishes exactly one new actor budget");
        Check(ready, "sealed refusal settles prediction without a transient"); Equal(9, budget, "only request2 consumed");
        Equal(accepted, p.Host.Inputs.AcceptedInputs, "sealed missing request stays refused");
        Equal(9, p.Host.Budget(kind), "late request cannot change sealed budget");
    }
    private static void Refusal(WorldInputKind kind)
    {
        var p = new Pair(); p.Client.Predict(kind); p.Client.Predict(kind); p.Deliver(2, kind);
        var refused = p.Request(1, kind); refused.HostTime = 8;
        p.HostConnection.Deliver(2, WorldCodec.Input(refused));
        uint prefix = Prefix(p.Host.Actor, kind); int sent = p.Host.States.Sent.Count;
        p.Client.ReceiveActor(p.Host.ActorRecord); p.Confirm(kind, 2); bool ready = p.Client.Systems();
        var replay = p.Request(1, kind); replay.HostTime = 10; long accepted = p.Host.Inputs.AcceptedInputs;
        p.HostConnection.Deliver(2, WorldCodec.Input(replay));
        Console.WriteLine("MEASURE " + kind + " refused1 prefix=" + prefix + " publications=" + sent
            + " replay-accepted=" + (p.Host.Inputs.AcceptedInputs - accepted));
        Equal(2u, prefix, "gate refusal closes lower hole"); Check(ready, "refusal permits canonical budget");
        Equal(9, p.Client.Budget(kind), "refused prediction is refunded only after terminal decision");
        Equal(accepted, p.Host.Inputs.AcceptedInputs, "gate-refused request cannot later fire");
    }
    private static void HandlerRefusal(WorldInputKind kind)
    {
        var p = new Pair(); p.Client.Predict(kind); p.Client.Predict(kind); p.Host.Refuse = 1;
        p.Deliver(2, kind); p.Deliver(1, kind); p.Client.ReceiveActor(p.Host.ActorRecord); p.Confirm(kind, 2);
        Check(p.Client.Systems(), "handler refusal closes lower prefix after native refusal");
        Equal(2u, Prefix(p.Host.Actor, kind), "handler refusal does not regress coverage");
        Equal(9, p.Client.Budget(kind), "handler refusal consumes no budget");
    }
    private static void Reverse(WorldInputKind kind)
    {
        var p = new Pair(); p.Client.Predict(kind); p.Client.Predict(kind); p.Deliver(1, kind);
        var first = p.Host.ActorRecord; p.Deliver(2, kind); var second = p.Host.ActorRecord;
        p.Client.ReceiveActor(first); p.Confirm(kind, 2); p.Confirm(kind, 1);
        Check(!p.Client.Systems(), "reverse confirmations retain highest causal prerequisite");
        Equal(8, p.Client.Budget(kind), "older actor cannot refill after confirmation2");
        p.Client.ReceiveActor(second); Check(p.Client.Systems(), "second actor closes both confirmations");
        Equal(8, p.Client.Budget(kind), "no double debit from surviving prediction objects");
        Check(!p.Client.ReceiveActor(first), "world rejects stale actor after repair");
        Equal(8, p.Client.Budget(kind), "stale publication cannot change budget");
    }
    private static void Rearm(WorldInputKind kind)
    {
        var p = new Pair(); p.Client.Predict(kind); p.Client.Predict(kind); p.Deliver(2, kind);
        p.Client.Inputs.Submit(WorldInputKind.Rearm, Array.Empty<byte>()); p.Deliver(1, WorldInputKind.Rearm);
        p.Client.ReceiveActor(p.Host.ActorRecord);
        Check(p.Client.Systems(true), "real full-rearm stores and ammo application succeeds");
        Equal(10, p.Client.Budget(kind), "old-epoch predictions do not subtract from refilled budget");
        Equal(2u, Prefix(p.Host.Actor, kind), "accepted rearm seals preceding epoch and retains coverage");
        uint sequence = p.Client.Predict(kind); Equal(3u, sequence, "new epoch continues same-life numbers");
        p.Deliver(sequence, kind); p.Client.ReceiveActor(p.Host.ActorRecord); p.Confirm(kind, sequence);
        Check(p.Client.Systems(), "first new-epoch request applies"); Equal(9, p.Client.Budget(kind), "new epoch spends exactly one");
    }
    private static void ReturnWithoutTransients(WorldInputKind kind)
    {
        var p = new Pair();
        for (uint i = 1; i <= 48; i++) { p.Host.Refuse = i; p.HostConnection.Deliver(2, WorldCodec.Input(p.Request(i, kind))); }
        var returning = p.NewClient(); returning.ReceiveActor(p.Host.ActorRecord);
        Check(returning.Systems(), "fresh process applies baseline with no transient confirmation");
        uint sequence = returning.Predict(kind);
        Console.WriteLine("MEASURE " + kind + " process-return prefix=" + Prefix(returning.Actor, kind) + " next=" + sequence);
        Equal(49u, sequence, "actor alone continues high per-life input prefix");
        Equal(9, returning.Budget(kind), "first prediction spends one canonical unit");
    }
    private static void ReturnWithOldMunition()
    {
        var p = new Pair(); p.Client.Predict(WorldInputKind.MunitionRelease); p.Deliver(1, WorldInputKind.MunitionRelease);
        var old = p.Host.Transients.Single(); p.Host.Inputs.ResetPeer(2);
        var returning = p.NewClient(); returning.ReceiveActor(p.Host.ActorRecord); Check(returning.Systems(), "returning budget ready");
        uint sequence = returning.Predict(WorldInputKind.MunitionRelease);
        var predicted = returning.PredictionNative(sequence); returning.Confirm(old);
        Console.WriteLine("MEASURE active-old-munition old-request=1 new-request=" + sequence
            + " pending=" + returning.PendingMunitions + " old-adopted=" + returning.Adopted(old.Id, predicted));
        Equal(2u, sequence, "same-life restart cannot reuse active old request identity");
        Equal(1, returning.PendingMunitions, "old confirmation cannot remove fresh prediction");
        Check(!returning.Adopted(old.Id, predicted), "actual ApplyMunition cannot attach old record to fresh launch");
        long accepted = p.Host.Inputs.AcceptedInputs; p.Deliver(1, WorldInputKind.MunitionRelease);
        Equal(accepted, p.Host.Inputs.AcceptedInputs, "ResetPeer retains weapon duplicate history");
        p.HostConnection.Deliver(2, WorldCodec.Input(p.Request(sequence, WorldInputKind.MunitionRelease)));
        Equal(8, p.Host.Budget(WorldInputKind.MunitionRelease), "new return request consumes second store");
    }
    private static void ExactPrediction()
    {
        var p = new Pair(); uint sequence = p.Client.Predict(WorldInputKind.MunitionRelease);
        var native = p.Client.PredictionNative(sequence);
        p.Client.Confirm(p.Record(WorldInputKind.MunitionRelease, sequence, 6, 3, 100));
        p.Client.Confirm(p.Record(WorldInputKind.MunitionRelease, sequence, 7, 2, 101));
        Equal(1, p.Client.PendingMunitions, "same request with stale life or epoch cannot match");
        var current = p.Record(WorldInputKind.MunitionRelease, sequence, 7, 3, 102);
        p.Client.Confirm(current);
        Equal(0, p.Client.PendingMunitions, "exact life/epoch/request consumes prediction");
        Check(p.Client.Adopted(current.Id, native), "whole ApplyMunition adopts exact native prediction");
        p.Client.Confirm(current); Check(p.Client.Adopted(current.Id, native), "duplicate confirmation keeps identity");
    }
    private static void ResetPeerHistory()
    {
        var p = new Pair();
        foreach (var kind in Budgets) p.HostConnection.Deliver(2, WorldCodec.Input(p.Request(1, kind)));
        p.Host.Inputs.ResetPeer(2);
        long accepted = p.Host.Inputs.AcceptedInputs;
        foreach (var kind in Budgets) p.HostConnection.Deliver(2, WorldCodec.Input(p.Request(1, kind)));
        Console.WriteLine("MEASURE reset-peer replay-accepted=" + (p.Host.Inputs.AcceptedInputs - accepted));
        Equal(accepted, p.Host.Inputs.AcceptedInputs, "same-life route reset preserves all three weapon histories");
        foreach (var kind in Budgets) Equal(9, p.Host.Budget(kind), "reset cannot replay native consumption: " + kind);
    }
    private static void Stale(WorldInputKind kind)
    {
        var p = new Pair(); var stale = p.Request(1, kind); stale.Life = 6;
        p.HostConnection.Deliver(2, WorldCodec.Input(stale)); stale.Life = 7; stale.LoadoutEpoch = 2;
        p.HostConnection.Deliver(2, WorldCodec.Input(stale));
        Equal(0L, p.Host.Inputs.AcceptedInputs, "stale identity cannot reach consumption");
        Equal(0u, Prefix(p.Host.Actor, kind), "stale identity cannot complete current stream");
        Equal(10, p.Host.Budget(kind), "stale commands leave canonical budget intact");
        p.Client.Confirm(p.Record(kind, 50, 6, 3, 100)); p.Client.Confirm(p.Record(kind, 50, 7, 2, 101));
        Check(p.Client.Systems(), "old-life/epoch confirmation cannot block current aircraft");
    }
    private static void SealMissingNative()
    {
        var p = new Pair(); p.HostConnection.Deliver(2, WorldCodec.Input(p.Request(2, WorldInputKind.GunShot)));
        p.Host.NativeMissing = true;
        var seal = typeof(WorldInputChannel).GetMethod("SealPeer", BindingFlags.Instance | BindingFlags.NonPublic);
        if (seal != null) seal.Invoke(p.Host.Inputs, new object[] { 2UL });
        Equal(2u, p.Host.Actor.GunInputSequence, "return baseline seals with missing native body");
        Equal(9, p.Host.Actor.GunAmmo, "sealing never replaces canonical budget with missing native values");
        var fresh = p.Request(1, WorldInputKind.GunShot); p.Host.NativeMissing = false;
        p.HostConnection.Deliver(2, WorldCodec.Input(fresh)); Equal(9, p.Host.Budget(WorldInputKind.GunShot), "sealed gap remains refused");
    }
    private static void HandlerException()
    {
        var p = new Pair(); p.Host.ThrowAfterConsume = true;
        bool threw = false;
        try { p.HostConnection.Deliver(2, WorldCodec.Input(p.Request(1, WorldInputKind.GunShot))); }
        catch (InvalidOperationException) { threw = true; }
        Check(threw, "native boundary fault reached channel finally");
        Equal(1u, p.Host.Actor.GunInputSequence, "finally publishes completed request"); Equal(9, p.Host.Actor.GunAmmo, "publication captures post-mutation ammo");
    }
    internal static uint Prefix(WorldActorState state, WorldInputKind kind) => kind == WorldInputKind.GunShot ? state.GunInputSequence
        : kind == WorldInputKind.Countermeasure ? state.CountermeasureInputSequence : state.ReleaseInputSequence;
}

internal sealed class FixtureClock { internal double Now = 10; }
internal sealed class Pair
{
    internal readonly FixtureClock Clock = new FixtureClock();
    internal readonly GameSession HostSession = new GameSession { IsHost = true, LocalPeerId = 1 };
    internal readonly ConnectionManager HostConnection = new ConnectionManager();
    internal readonly NativeWorldReplication Host;
    internal NativeWorldReplication Client;
    internal readonly List<WorldInput> Requests = new List<WorldInput>();
    private ConnectionManager _clientConnection;
    internal Pair()
    {
        Host = new NativeWorldReplication(HostSession, HostConnection, Clock);
        Client = NewClient(); Client.ReceiveActor(Host.ActorRecord);
    }
    internal NativeWorldReplication NewClient()
    {
        var session = new GameSession { LocalPeerId = 2 }; session.Player.LoadoutEpoch = HostSession.Player.LoadoutEpoch;
        _clientConnection = new ConnectionManager();
        var result = new NativeWorldReplication(session, _clientConnection, Clock);
        HostConnection.Send = (peer, bytes) => { if ((PacketType)bytes[0] == PacketType.WorldClockReply) _clientConnection.Deliver(1, bytes); };
        _clientConnection.Send = (peer, bytes) => {
            if ((PacketType)bytes[0] == PacketType.WorldClockRequest) HostConnection.Deliver(2, bytes);
            else if ((PacketType)bytes[0] == PacketType.WorldInput) Requests.Add(WorldCodec.ReadInput(bytes));
        };
        result.Inputs.Update(); InputCoverageBudgetFixture.Check(result.Inputs.HasClock, "real channel clock exchange");
        return result;
    }
    internal WorldInput Request(uint sequence, WorldInputKind kind) => new WorldInput { Scope = Host.Scope, Life = 7,
        LoadoutEpoch = HostSession.Player.LoadoutEpoch, Sequence = sequence, Kind = kind, HostTime = Clock.Now, Payload = Array.Empty<byte>() };
    internal void Deliver(uint sequence, WorldInputKind kind)
    {
        var request = Requests.LastOrDefault(x => x.Sequence == sequence && x.Kind == kind) ?? Request(sequence, kind);
        HostConnection.Deliver(2, WorldCodec.Input(request));
    }
    internal void Confirm(WorldInputKind kind, uint sequence)
        => Client.Confirm(Host.Transients.Last(x => x.Kind == Kind(kind) && WorldMotionState.Deserialize(x.Payload).Request == sequence));
    internal static WorldObjectKind Kind(WorldInputKind kind) => kind == WorldInputKind.GunShot ? WorldObjectKind.Bullet
        : kind == WorldInputKind.Countermeasure ? WorldObjectKind.Countermeasure : WorldObjectKind.Munition;
    internal WorldRecord Record(WorldInputKind kind, uint request, uint life, uint epoch, ulong id)
        => new WorldRecord(Host.Scope, id, 1, Kind(kind), 2, life, "AIM", new WorldMotionState { Request = request, Epoch = epoch,
            Lifetime = 100, Source = Host.ActorRecord.Id }.Serialize(), Clock.Now);
}

namespace TCAMultiplayer.Sync
{
    internal sealed class FixtureStates
    {
        internal readonly ReplicatedWorld World;
        internal readonly List<WorldRecord> Sent = new List<WorldRecord>();
        internal FixtureStates(bool host, FixtureClock clock) { World = new ReplicatedWorld(host, new WorldScope(123, 4), () => clock.Now); }
        internal void SendRecordReliably(WorldRecord record) { Sent.Add(WorldCodec.ReadRecord(WorldCodec.Record(record))); }
    }
    internal sealed class FixtureApplication { internal bool Pending => false; internal void Invalidate() { } }
    internal sealed class FixtureSchedule { internal void Changed(ulong id, WorldObjectKind kind) { } }
    internal sealed class FixtureRemotes { internal void RemovePeerForLife(ulong peer, uint life) { throw new Exception("Unexpected structure repair"); } }
    internal sealed class RemoteCampaignMissile : Component
    {
        internal bool Ensure(Munition m, WorldMotionState p, FixtureOrigin o, Func<ulong, Target> resolve, double sourceHostTime = 0.0) => throw new Exception("Unexpected native flight boundary");
        internal bool Matches(Munition m, WorldMotionState p, FixtureOrigin o) => false;
    }
    internal sealed class FixtureOrigin { internal Vector3 AbsoluteToLocal(double x, double y, double z) => new Vector3((float)x, (float)y, (float)z); }
    internal sealed partial class NativeWorldReplication
    {
        private sealed class View
        {
            internal WorldRecord Record; internal Component Native; internal uint AppliedVersion, NativeLoadoutEpoch;
            internal FixtureApplication Application = new FixtureApplication(); internal bool Deferred;
        }
        private sealed class Shot { internal uint Life; internal WorldMotionState State; internal bool Flare; }
        private readonly GameSession _session;
        private readonly WorldInputChannel _inputs;
        private readonly FixtureStates _states;
        private readonly FixtureClock _clock;
        private readonly FixtureOrigin _origin = new FixtureOrigin();
        private readonly FixtureSchedule _viewSchedule = new FixtureSchedule();
        private readonly FixtureRemotes _remotes = new FixtureRemotes();
        private readonly Dictionary<ulong, View> _views = new Dictionary<ulong, View>();
        private readonly Dictionary<ulong, ulong> _playerObjects = new Dictionary<ulong, ulong>();
        private readonly Dictionary<uint, Shot> _predictedBullets = new Dictionary<uint, Shot>();
        private readonly Dictionary<uint, Shot> _predictedCountermeasures = new Dictionary<uint, Shot>();
        private readonly Dictionary<uint, MunitionBody> _predictedMunitions = new Dictionary<uint, MunitionBody>();
        private readonly Dictionary<ulong, MunitionBody> _munitions = new Dictionary<ulong, MunitionBody>();
        private readonly Dictionary<Component, MunitionBody> _munitionBodies = new Dictionary<Component, MunitionBody>();
        private static readonly FieldInfo LauncherWeapons = HarmonyLib.AccessTools.Field(typeof(Launcher), "Weapons");
        private static readonly FieldInfo NativeWeaponGroups = HarmonyLib.AccessTools.Field(typeof(FireControl), "weaponGroups");
        private static readonly FieldInfo SelectedWeaponGroup = HarmonyLib.AccessTools.Field(typeof(FireControl), "selectedGroupIndex");
        private uint _pendingRearm, _pendingRearmLife, _pendingRearmEpoch, _queuedRearmLife;
        private WorldScope _pendingRearmScope, _queuedRearmScope;
        private AmmoBeltRearmRequest _pendingRearmOperation, _queuedRearm;
        // Dialog lifecycle is covered by NativeRearmEditingFixture; this budget
        // fixture supplies the native-editing boundary to the extracted adapters.
        internal Func<bool> LocalLoadoutEditing;
        private bool RearmPending => false;
        private bool _materializingMunition;
        private static Action<Store> _captureMunitionAllocation;
        private readonly UniAircraft _aircraft;
        private readonly View _aircraftView;
        private Action<WorldRecord, UniAircraft> RebuildLivingLocalAircraft;
        private Func<ulong, Target, bool, bool> RadarState = (peer, target, active) => true;
        internal uint Refuse; internal bool ThrowAfterConsume, NativeMissing;
        internal readonly List<WorldRecord> Transients = new List<WorldRecord>();
        internal WorldScope Scope => World.Scope;
        internal ReplicatedWorld World => _states.World;
        internal bool Active => Scope.IsValid;
        internal WorldInputChannel Inputs => _inputs;
        internal FixtureStates States => _states;
        internal WorldRecord ActorRecord => _session.IsHost ? World.Objects[_playerObjects[2]] : _aircraftView.Record;
        internal WorldActorState Actor => WorldActorState.Deserialize(ActorRecord.Payload);
        internal int PendingMunitions => _predictedMunitions.Count;
        internal NativeWorldReplication(GameSession session, ConnectionManager connection, FixtureClock clock)
        {
            _session = session; _clock = clock; _states = new FixtureStates(session.IsHost, clock);
            _inputs = new WorldInputChannel(session, connection, Scope, () => clock.Now);
            _aircraft = new GameObject().AddComponent<UniAircraft>();
            _aircraft.Stores = new GameObject().AddComponent<StoresManagement>(); _aircraft.Stores.Own = _aircraft;
            _aircraft.FireControl.Stores = _aircraft.Stores; _aircraft.Stores.AddStation(1, 10); _aircraft.FireControl.ResetWeapons();
            GameDataLoadouts.Definition = new Loadout { Build = stores => stores.AddStation(1, 10) };
            var actor = new WorldActorState { Alive = true, Motion = new AircraftStatePacket { PlayerId = 2 }, LoadoutEpoch = 3,
                Loadout = "fixture", GunAmmo = 10, Flares = 10, Chaff = 10, Stores = CaptureStores(2) };
            var record = session.IsHost ? World.Create(WorldObjectKind.Aircraft, 2, 7, "fixture", actor.Serialize())
                : new WorldRecord(Scope, 1, 1, WorldObjectKind.Aircraft, 2, 7, "fixture", actor.Serialize());
            _aircraftView = new View { Record = record, Native = _aircraft, NativeLoadoutEpoch = 3 };
            _views[record.Id] = _aircraftView; _playerObjects[2] = record.Id;
            WireProduction();
        }
        internal bool ReceiveActor(WorldRecord record)
        {
            if (!World.Accept(record)) return false;
            _aircraftView.Record = record; _session.Player.LoadoutEpoch = Actor.LoadoutEpoch;
            ObserveAuthoritativeInputCoverage(record); return true;
        }
        internal bool Systems(bool newEpoch = false) => EnsureAircraftSystems(_aircraftView, Actor, newEpoch);
        internal bool Ammo() => ApplyAmmo(2, Actor);
        internal bool Stores() => ApplyStores(2, Actor, false, _aircraftView);
        internal int Budget(WorldInputKind kind) => kind == WorldInputKind.GunShot ? _aircraft.FireControl.Gun.Ammo
            : kind == WorldInputKind.Countermeasure ? _aircraft.Countermeasures.Flares : _aircraft.Stores.StationToLaunchers[1].LoadedWeaponCount;
        internal uint Predict(WorldInputKind kind)
        {
            uint sequence = _inputs.Submit(kind, Array.Empty<byte>());
            InputCoverageBudgetFixture.Check(sequence != 0, "prediction requires real admitted local submission");
            var state = new WorldMotionState { Epoch = _session.Player.LoadoutEpoch, Request = sequence, Lifetime = 100 };
            if (kind == WorldInputKind.MunitionRelease)
            {
                var native = ConsumeStore();
                var body = new MunitionBody { State = state, Life = 7, Native = native, Root = native.gameObject, BornAt = _clock.Now };
                _predictedMunitions[sequence] = body; _munitionBodies[native] = body;
            }
            else
            {
                var shot = new Shot { Life = 7, State = state, Flare = true };
                if (kind == WorldInputKind.GunShot) { _aircraft.FireControl.Gun.Ammo--; _predictedBullets[sequence] = shot; }
                else { _aircraft.Countermeasures.Flares--; _predictedCountermeasures[sequence] = shot; }
            }
            return sequence;
        }
        internal Component PredictionNative(uint sequence) => _predictedMunitions[sequence].Native;
        internal bool Adopted(ulong id, Component native) => _views.TryGetValue(id, out var view) && ReferenceEquals(native, view.Native);
        internal void Confirm(WorldRecord record)
        {
            ObserveAuthoritativeInputCoverage(record);
            if (record.Kind != WorldObjectKind.Munition) return; // Shot objects deliberately remain pending: actual budget code must cover them.
            if (!_views.TryGetValue(record.Id, out var view)) _views[record.Id] = view = new View { Record = record };
            view.Record = record;
            // Exact whole production method; absent native catalog stops only after
            // life/epoch/request matching. Readiness must remain false at this boundary.
            InputCoverageBudgetFixture.Equal(false, ApplyMunition(view), "unavailable native catalog cannot claim a ready replica");
        }
        private Munition ConsumeStore()
        {
            var native = _aircraft.Stores.StationToLaunchers[1].ReleaseNextWeapon();
            if (native == null) throw new Exception("fixture native store exhausted");
            _aircraft.Stores.RemoveStoreFromStation(native); native.IsLaunched = true; native.transform.Parent = null;
            return native;
        }
        private void Consume(ulong peer, WorldInput input)
        {
            if (Refuse == input.Sequence) { _inputs.Reject(peer, input, WorldInputRejection.NoAmmo); return; }
            if (input.Kind == WorldInputKind.GunShot) _aircraft.FireControl.Gun.Ammo--;
            else if (input.Kind == WorldInputKind.Countermeasure) _aircraft.Countermeasures.Flares--;
            else ConsumeStore();
            if (ThrowAfterConsume) throw new InvalidOperationException("injected native consume failure");
            var state = new WorldMotionState { Request = input.Sequence, Epoch = input.LoadoutEpoch, Lifetime = 100, Source = ActorRecord.Id };
            Transients.Add(World.Create(Pair.Kind(input.Kind), peer, input.Life, "AIM", state.Serialize()));
        }
        // Explicit native acceptance boundary: no gate/coverage/budget logic here.
        private void AcceptGunShot(ulong peer, WorldInput input) => Consume(peer, input);
        private void AcceptCountermeasure(ulong peer, WorldInput input) => Consume(peer, input);
        private void AcceptRelease(ulong peer, WorldInput input) => Consume(peer, input);
        private void AcceptCurrentAircraftRearm(ulong peer, WorldInput input)
        {
            var actor = Actor; _aircraft.Stores.LoadLoadout(GameDataLoadouts.Definition);
            ApplyAcceptedRearmSelection(_session.Player, "fixture", actor, new AmmoBeltRearmRequest { Loadout = "fixture" });
            CaptureAmmo(peer, actor); _states.SendRecordReliably(World.Update(ActorRecord.Id, actor.Serialize()));
        }
        private void AcceptAircraft(ulong peer, WorldInput input) { throw new Exception("Unexpected pose boundary"); }
        private void AcceptEndSortie(ulong peer, WorldInput input) { throw new Exception("Unexpected sortie boundary"); }
        private void AcceptEnvironmentDamage(ulong peer, WorldInput input) { throw new Exception("Unexpected damage boundary"); }
        private bool IsNativeAircraftCommandReady(ulong peer, WorldInput input) => !NativeMissing;
        private UniAircraft GetPlayerAircraft(ulong peer) => NativeMissing ? null : _aircraft;
        private bool IsNativeActorRestoring(ulong peer) => false;
        private static bool HasRequiredAircraftStructure(WorldRecord record, WorldActorState actor, UniAircraft native) => true;
        private static bool DeferNativeApplication(View view) { view.Deferred = true; return false; }
        private static void MarkNativeMismatch(View view) { }
        private bool ApplyAmmoBelt(ulong peer, WorldActorState state) => true;
        private bool AmmoBeltMatches(ulong peer, WorldActorState state) => true;
        private void CaptureAmmoBelt(ulong peer, WorldActorState state) { }
        private static void ApplyOnlineAmmoLimits(UniAircraft aircraft) { }
        private static ref int FlareAmmo(CountermeasureLauncher launcher) => ref launcher.Flares;
        private static ref int ChaffAmmo(CountermeasureLauncher launcher) => ref launcher.Chaff;
        private bool IsCanonicalTargetTerminal(ulong target) => false;
        private Target ResolveTarget(ulong id) => null;
        private ulong ResolveTargetId(Target target) => 0;
        private bool ResolveTransientTarget(ulong id, out Target target) { target = null; return true; }
        private Target ResolveTransientNativeTarget(ulong id) => null;
        private static StoreData BombletData(Bomblet body) => body.storeData;
        private RemoteCampaignMissile AttachMunitionPresentation(Munition native, WorldMotionState state, double sourceHostTime = 0.0) => throw new Exception("Unexpected presentation boundary");
        private void TrackMunitionView(View view, Component native, WorldMotionState state, StoreData data) => throw new Exception("Unexpected spawn boundary");
        private bool RetireMunitionView(View view) => throw new Exception("Unexpected lifetime boundary");
        private void RejectPredictedMunition(uint sequence) => throw new Exception("Unexpected replacement boundary");
        private static void DestroyTransientAllocation(GameObject root) => UnityEngine.Object.Destroy(root);
        private bool ApplyTransientEffect(View view, WorldMotionState state, bool body, bool bullet) => throw new Exception("Unexpected effect boundary");
        private static bool FiniteTransient(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool FiniteTransient(Vector3 value) => FiniteTransient(value.x) && FiniteTransient(value.y) && FiniteTransient(value.z);
    }
}

namespace TCAMultiplayer.Core
{
    internal enum GameState { Spawning, InGame, Respawning, CatchingUp }
    internal sealed class GameStateMachine { internal GameState CurrentState = GameState.InGame; }
    internal sealed class PlayerInfo
    {
        internal ulong PeerId = 2; internal uint LifeId = 7, LoadoutEpoch = 3;
        internal bool IsConnected = true, IsAlive = true, IsJoiningMission, IsAwaitingRespawn;
        internal string SelectedAircraft = "fixture", SelectedLoadout = "fixture";
    }
    internal sealed class GameSession
    {
        internal bool IsHost; internal ulong LocalPeerId;
        internal readonly PlayerInfo Player = new PlayerInfo(); internal readonly GameStateMachine StateMachine = new GameStateMachine();
        internal PlayerInfo GetPlayer(ulong id) => id == 2 ? Player : null;
        internal PlayerInfo GetLocalPlayer() => Player;
    }
    internal sealed class FixtureRouter
    {
        private readonly Dictionary<PacketType, Action<ulong, byte[]>> _handlers = new Dictionary<PacketType, Action<ulong, byte[]>>();
        internal void Register(PacketType type, Action<ulong, byte[]> handler) { _handlers[type] = handler; }
        internal void Unregister(PacketType type, Action<ulong, byte[]> handler) { _handlers.Remove(type); }
        internal void Deliver(ulong peer, byte[] bytes) { _handlers[(PacketType)bytes[0]](peer, bytes); }
    }
    internal sealed class ConnectionManager
    {
        internal bool IsConnected = true; internal readonly FixtureRouter Router = new FixtureRouter();
        internal Action<ulong, byte[]> Send;
        internal void SendReliable(ulong peer, byte[] bytes) => Send?.Invoke(peer, bytes);
        internal void SendUnreliable(ulong peer, byte[] bytes) => Send?.Invoke(peer, bytes);
        internal void Deliver(ulong peer, byte[] bytes) => Router.Deliver(peer, bytes);
    }
}
namespace TCAMultiplayer.Protocol
{
    // Pose codec is irrelevant to budget assertions; actor/motion/wire codecs above are real.
    internal struct AircraftStatePacket { internal ulong PlayerId; }
    internal static class PacketSerializer
    {
        internal const int AircraftStateMinBytes = 8;
        internal static byte[] SerializeAircraftState(AircraftStatePacket packet) => BitConverter.GetBytes(packet.PlayerId);
        internal static AircraftStatePacket DeserializeAircraftState(byte[] bytes) => new AircraftStatePacket { PlayerId = BitConverter.ToUInt64(bytes, 0) };
    }
    internal sealed class AmmoBeltRearmRequest { internal string Loadout; internal bool BeltOnly; }
}
namespace UnityEngine
{
    public class Object
    {
        public bool Dead;
        public static bool operator ==(Object a, Object b) => ReferenceEquals(a, null) ? ReferenceEquals(b, null) || b.Dead
            : ReferenceEquals(b, null) ? a.Dead : ReferenceEquals(a, b);
        public static bool operator !=(Object a, Object b) => !(a == b);
        public override bool Equals(object value) => ReferenceEquals(this, value);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
        public static void Destroy(GameObject value) { value.Dead = true; value.SetActive(false); foreach (var c in value.Components) c.Dead = true; }
        public static T Instantiate<T>(T prefab) where T : Object => throw new Exception("Unexpected prefab boundary");
    }
    public class GameObject : Object
    {
        internal readonly List<Component> Components = new List<Component>(); public bool activeInHierarchy = true;
        public readonly Transform transform = new Transform();
        public void SetActive(bool value) { activeInHierarchy = value; }
        public T AddComponent<T>() where T : Component, new() { var c = new T { gameObject = this }; Components.Add(c); return c; }
        public T GetComponent<T>() where T : Component => Components.OfType<T>().FirstOrDefault(c => c != null);
    }
    public class Component : Object
    {
        public GameObject gameObject; public Transform transform => gameObject.transform;
        public T GetComponent<T>() where T : Component => gameObject.GetComponent<T>();
    }
    public class Transform
    {
        public Transform Parent; public Vector3 position; public Quaternion rotation;
        public bool IsChildOf(Transform other) => ReferenceEquals(this, other) || (Parent?.IsChildOf(other) ?? false);
        public void SetPositionAndRotation(Vector3 p, Quaternion q) { position = p; rotation = q; }
    }
    public struct Vector3
    {
        public float x, y, z; public Vector3(float a, float b, float c) { x = a; y = b; z = c; }
        public static Vector3 operator +(Vector3 a, Vector3 b) => new Vector3(a.x + b.x, a.y + b.y, a.z + b.z);
    }
    public struct Quaternion { public float x, y, z, w; public Quaternion(float a, float b, float c, float d) { x = a; y = b; z = c; w = d; } }
    public static class Resources { public static T Load<T>(string path) where T : Object => throw new Exception("Unexpected resource boundary"); }
}
namespace HarmonyLib
{
    public static class AccessTools { public static FieldInfo Field(Type type, string name) => type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic); }
}
namespace Falcon.Targeting
{
    public class Target : Component { }
    public class Radar { public bool IsActive; public Target LockedTarget; }
    public class CountermeasureLauncher
    { public int Flares = 10, Chaff = 10; public int GetFlareCount() => Flares; public int GetChaffAmmo() => Chaff; }
}
namespace TCAMultiplayer.Combat
{
    internal static class RadarSyncSystem { internal static bool NativeRadarMatches(object radar, object owner, object target, bool active) => true; }
}
namespace Falcon.World { public static class FloatingOrigin { public static Vector3 TotalOffset; } }
namespace Falcon.Stores
{
    public class StoreData { public string Name; }
    public class Store : Component { public StoreData Data; }
    public class Munition : Store
    {
        public bool IsLaunched, IsJettisoned, HasExploded; public float SecondsSinceLaunch;
        public void Launch(Vector3 velocity) => throw new Exception("Unexpected native launch boundary");
    }
    public class Bomblet : Component
    {
        public bool enabled, IsLaunched; public Target OwnShip; public Vector3 Position, Velocity; public StoreData storeData;
        public void Launch(StoreData data, Target owner, Vector3 position, Vector3 velocity) => throw new Exception("Unexpected bomblet boundary");
    }
    public class Loadout { public string Name = "fixture"; public Action<StoresManagement> Build; }
    public class StoresManagement : Component
    {
        public UniAircraft Own;
        public string LastLoadoutName = "fixture";
        public readonly SortedDictionary<int, Launcher> StationToLaunchers = new SortedDictionary<int, Launcher>();
        public readonly SortedDictionary<int, List<Store>> StationToSpawnedStore = new SortedDictionary<int, List<Store>>();
        public void LoadLoadout(Loadout definition)
        {
            StationToLaunchers.Clear(); StationToSpawnedStore.Clear();
            Own.Fuel.CurrentFuelWeightKg = 100; Own.Fuel.ExternalTanks.Clear();
            Own.FireControl.Gun.Ammo = 10; Own.Countermeasures.Flares = 10; Own.Countermeasures.Chaff = 10;
            definition.Build(this); LastLoadoutName = definition.Name; Own.FireControl.ResetWeapons();
        }
        public void AddStation(int station, int count)
        {
            var launcher = new Launcher { StationNumber = station, FireOrder = station, LoadedWeaponName = "AIM" };
            var stores = new List<Store>();
            for (int i = 0; i < count; i++)
            {
                var weapon = new GameObject().AddComponent<Munition>(); weapon.Data = new StoreData { Name = "AIM" };
                weapon.transform.Parent = Own.transform; stores.Add(weapon); launcher.Add(weapon);
            }
            StationToLaunchers[station] = launcher; StationToSpawnedStore[station] = stores;
        }
        public void RemoveStoreFromStation(Store store) { foreach (var list in StationToSpawnedStore.Values) if (list.Remove(store)) break; }
    }
}
namespace Falcon.Weapons
{
    public class Gun2 { public int Ammo = 10; }
    public class Launcher
    {
        private readonly Queue<Munition> Weapons = new Queue<Munition>();
        public int StationNumber, FireOrder; public string LoadedWeaponName; public GameObject Model;
        public bool GetIsOrphaned() => false; public int LoadedWeaponCount => Weapons.Count;
        public Munition PeekNextWeapon() => Weapons.Count == 0 ? null : Weapons.Peek();
        public Munition ReleaseNextWeapon() => Weapons.Count == 0 ? null : Weapons.Dequeue();
        public void Add(Munition weapon) => Weapons.Enqueue(weapon);
    }
}
namespace Falcon.Vehicles
{
    public class WeaponGroup
    {
        public readonly Queue<Launcher> Launchers = new Queue<Launcher>(); public string Name;
        public void AddLauncher(Launcher launcher) { Name = launcher.LoadedWeaponName; Launchers.Enqueue(launcher); }
    }
    public class FireControl
    {
        public Gun2 Gun = new Gun2(); public StoresManagement Stores;
        private readonly List<WeaponGroup> weaponGroups = new List<WeaponGroup>(); private int selectedGroupIndex;
        public IEnumerable<WeaponGroup> GetAllWeaponGroups() => weaponGroups;
        public void ResetWeapons()
        {
            weaponGroups.Clear(); selectedGroupIndex = 0;
            foreach (var launcher in Stores.StationToLaunchers.Values)
            {
                var group = weaponGroups.FirstOrDefault(x => x.Name == launcher.LoadedWeaponName);
                if (group == null) { group = new WeaponGroup(); weaponGroups.Add(group); }
                group.AddLauncher(launcher);
            }
        }
    }
}
namespace Falcon.UniversalAircraft
{
    public class UniFuelTank { public float CurrentFuelWeightKg = 23, MaxFuelWeightKg = 100; public readonly List<UniFuelTank> ExternalTanks = new List<UniFuelTank>(); }
    public class UniAircraft : Component
    {
        public Radar Radar; public Target Target; public StoresManagement Stores;
        public FireControl FireControl = new FireControl(); public UniFuelTank Fuel = new UniFuelTank();
        public StoreData Data = new StoreData { Name = "fixture" }; public CountermeasureLauncher Countermeasures = new CountermeasureLauncher();
    }
}
namespace Falcon
{
    public static class GameDataLoadouts { public static Loadout Definition; public static Loadout GetByAircraftAndName(string aircraft, string loadout) => Definition; }
    public static class GameDataStores
    {
        // Deliberate absent native catalog. ApplyMunition still runs its complete
        // production matching prefix, then correctly reports native-not-ready.
        public static StoreData GetByName(string name) => null;
        public static Store SpawnStore(string name) => throw new Exception("Unexpected native spawn boundary");
    }
}
#endif
