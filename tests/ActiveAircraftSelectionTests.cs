using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx.Logging;
using Falcon.UniversalAircraft;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class ActiveAircraftSelectionTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static void SetField(object target, string name, object value)
            => target.GetType().GetField(name, Private).SetValue(target, value);

        private static AircraftStatePacket Pose(float time, double x = 100, string type = "AV8B")
            => new AircraftStatePacket { PlayerId = 2, AircraftType = type, Timestamp = time,
                PosX = x, PosY = 500, RotW = 1, VelX = 200 };

        private static WorldActorState CurrentActor() => new WorldActorState {
            Motion = new AircraftStatePacket { PlayerId = 2, AircraftType = "AV8B", SequenceNumber = 1,
                Timestamp = 10, PosX = 100, PosY = 500, RotW = 1, VelX = 200 },
            Alive = true, LoadoutEpoch = 4, Loadout = "Current stores", GunAmmo = 37,
            Flares = 11, Chaff = 6, AmmoBelt = "Armor Piercing", AmmoBeltCursor = 7, BeltOnlyEpoch = true,
            Stores = new[] { new WorldStoreSlot { Station = 2, Type = "AIM9", Count = 1 } } };

        private static WorldRecord Record(WorldActorState actor = null, WorldScope? scope = null,
            uint life = 9, ulong owner = 2, WorldObjectKind kind = WorldObjectKind.Aircraft)
            => new WorldRecord(scope ?? Scope, 1, 10, kind, owner, life, "AV8B", (actor ?? CurrentActor()).Serialize(), 100);

        private static void AssertCurrentStores(WorldActorState actor)
        {
            Assert.AreEqual("Current stores", actor.Loadout);
            Assert.AreEqual(4u, actor.LoadoutEpoch);
            Assert.AreEqual(37, actor.GunAmmo); Assert.AreEqual(11, actor.Flares); Assert.AreEqual(6, actor.Chaff);
            Assert.AreEqual("Armor Piercing", actor.AmmoBelt); Assert.AreEqual(7, actor.AmmoBeltCursor);
            Assert.IsTrue(actor.BeltOnlyEpoch, "a pose or repair cannot turn a belt-only epoch into a refill");
            Assert.AreEqual(1, actor.Stores.Length); Assert.AreEqual(2, actor.Stores[0].Station);
            Assert.AreEqual("AIM9", actor.Stores[0].Type); Assert.AreEqual(1, actor.Stores[0].Count);
        }

        // The real input gate, pose command handler and world publication run here.
        // Only the host-local native body is absent; CaptureAmmo therefore leaves
        // the canonical stores untouched. No native patches or game processes run.
        private sealed class Host : IDisposable
        {
            internal readonly GameSession Session;
            internal readonly ConnectionManager Connection;
            internal readonly WorldInputChannel Inputs;
            internal readonly WorldSyncChannel States;
            internal readonly NativeWorldReplication Adapter;
            internal readonly HashSet<(ulong Peer, uint Life)> Pending = new HashSet<(ulong, uint)>();
            internal readonly ulong Id;
            internal double Now = 100;
            internal PlayerInfo Player => Session.GetLocalPlayer();
            internal WorldRecord Canonical => States.World.Objects[Id];
            internal WorldActorState Actor => WorldActorState.Deserialize(Canonical.Payload);

            internal Host()
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("ActiveAircraftSelection"));
                Session = new GameSession(true) { SessionId = Scope.Session, MatchId = Scope.Match, LocalPeerId = 2 };
                var player = Session.AddPlayer(2, "Pilot");
                player.LifeId = 9; player.IsAlive = true; player.LoadoutEpoch = 4;
                player.ParticipatedMatch = Scope.Match; player.AwaitingFirstAircraft = false;
                player.SelectedAircraft = "AV8B"; player.SelectedLoadout = "Current stores";
                player.Kills = 3; player.Deaths = 5;
                foreach (var state in new[] { GameState.HostingLobby, GameState.Loading, GameState.Spawning, GameState.InGame })
                    Assert.IsTrue(Session.StateMachine.TryTransition(state));
                Connection = new ConnectionManager(new FakeNetworkHarness().CreateHost(2));
                Inputs = new WorldInputChannel(Session, Connection, Scope, () => Now);
                States = new WorldSyncChannel(Session, Connection, Scope, () => Now);
                Id = States.World.Create(WorldObjectKind.Aircraft, 2, 9, "AV8B", CurrentActor().Serialize()).Id;
                Adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                SetField(Adapter, "_session", Session); SetField(Adapter, "_states", States);
                SetField(Adapter, "_inputs", Inputs); SetField(Adapter, "_localAircraft", new Func<UniAircraft>(() => null));
                SetField(Adapter, "_playerObjects", new Dictionary<ulong, ulong> { [2] = Id });
                SetField(Adapter, "_pendingAircraftStreams", Pending);
                Inputs.Command += (Action<ulong, WorldInput>)Delegate.CreateDelegate(typeof(Action<ulong, WorldInput>),
                    Adapter, typeof(NativeWorldReplication).GetMethod("OnCommand", Private));
            }

            internal void Send(uint sequence, AircraftStatePacket motion, uint life = 9, WorldScope? scope = null)
            {
                var input = new WorldInput { Scope = scope ?? Scope, Life = life, LoadoutEpoch = Player.LoadoutEpoch,
                    Kind = WorldInputKind.AircraftPose, Sequence = sequence, HostTime = Now,
                    Payload = AmmoBeltAircraftRequest.Serialize(motion, "High Explosive") };
                typeof(WorldInputChannel).GetMethod("ProcessInput", Private).Invoke(Inputs, new object[] { 2UL, input });
            }

            public void Dispose() { Inputs.Dispose(); States.Dispose(); Connection.Dispose(); Session.Dispose(); }
        }

        [Test]
        public void MovingAv8bAfterQueuedSu25_ContinuesPublishingToObserver_RejectsQueuedTypeInCurrentLife()
        {
            using (var host = new Host())
            using (var observer = new WorldReturningMotionTests.Replica(false))
            {
                host.Player.SelectedAircraft = "Su25VVS"; host.Player.SelectedLoadout = "Next stores";
                host.Send(1, Pose(10.1f, 120));
                Assert.AreEqual(2u, host.Canonical.Version);
                Assert.AreEqual(120, host.Actor.Motion.PosX); Assert.AreEqual("AV8B", host.Canonical.Archetype);
                observer.Manager.HandleWorldStatePacket(host.Canonical, host.Actor.Motion, 1);
                Assert.AreEqual(120, observer.Peer.Buffer.GetInterpolatedState(1).PosX, .001);
                host.Now += .1;
                host.Send(2, Pose(10.2f, 140));
                observer.Manager.HandleWorldStatePacket(host.Canonical, host.Actor.Motion, 1.1f);
                Assert.IsTrue(observer.Peer.Buffer.TryGetDetailedStats(out var motionStats));
                Assert.AreEqual(2, motionStats.Count); Assert.AreEqual(10.2f, motionStats.NewestRemoteTime);
                Assert.That(observer.Peer.Buffer.GetInterpolatedState(1.1f).PosX,
                    Is.InRange(140.0, 160.0), "observer moves with the accepted pose and bounded velocity prediction");
                uint version = host.Canonical.Version;
                host.Send(3, Pose(10.3f, 160, "Su25VVS"));
                Assert.AreEqual(version, host.Canonical.Version, "queued next type cannot replace an active host-issued life");
                AssertCurrentStores(host.Actor);
                Assert.AreEqual("Su25VVS", host.Player.SelectedAircraft); Assert.AreEqual("Next stores", host.Player.SelectedLoadout);
                Assert.AreEqual(9u, host.Player.LifeId); Assert.AreEqual(4u, host.Player.LoadoutEpoch);
            }
        }

        [Test]
        public void QueuedLoadoutOnly_PoseAndReplicaRepairRetainCanonicalStoresBeltCursorAndEpoch()
        {
            using (var host = new Host())
            {
                host.Player.SelectedLoadout = "Future loadout";
                host.Send(1, Pose(10.1f, 120));
                AssertCurrentStores(host.Actor);
                var repaired = WorldActorState.Deserialize(WorldCodec.ReadRecord(WorldCodec.Record(host.Canonical)).Payload);
                NativeWorldReplication.WithActiveAircraftSelection(host.Player, host.Canonical.Archetype, repaired.Loadout, () => {
                    Assert.AreEqual("AV8B", host.Player.SelectedAircraft);
                    Assert.AreEqual("Current stores", host.Player.SelectedLoadout,
                        "the existing native spawner must read the current loadout when rebuilding a missing replica");
                    AssertCurrentStores(repaired);
                });
                Assert.AreEqual("Future loadout", host.Player.SelectedLoadout);
            }
        }

        [Test]
        public void ActorApplicationWhileWaitingForNativeBody_DoesNotOverwriteQueuedChoicesOrRequestRefill()
        {
            using (var host = new Host())
            {
                host.Player.SelectedAircraft = "Su25VVS"; host.Player.SelectedLoadout = "Next stores";
                var viewType = typeof(NativeWorldReplication).GetNestedType("View", BindingFlags.NonPublic);
                var view = Activator.CreateInstance(viewType, true);
                viewType.GetField("Record", Private).SetValue(view, host.Canonical);
                Assert.IsFalse((bool)typeof(NativeWorldReplication).GetMethod("ApplyAircraft", Private)
                    .Invoke(host.Adapter, new[] { view }), "packet receipt alone cannot complete native restoration");
                Assert.AreEqual("Su25VVS", host.Player.SelectedAircraft); Assert.AreEqual("Next stores", host.Player.SelectedLoadout);
                Assert.AreEqual(4u, host.Player.LoadoutEpoch); AssertCurrentStores(host.Actor);
            }
        }

        [Test]
        public void SameLifeReconnect_RecreatesCanonicalAv8b_ThenAcceptsFreshStreamDespiteQueuedSu25()
        {
            using (var host = new Host())
            {
                host.Player.SelectedAircraft = "Su25VVS"; host.Player.SelectedLoadout = "Next stores";
                host.Session.RestoreAircraftOnJoin = true;
                var canonical = host.Adapter.GetLocalAircraftRecord();
                Assert.IsTrue(SpawnManager.TryResolveAircraftSelection(host.Session, canonical, out var type, out var loadout, out var belt));
                Assert.AreEqual("AV8B", type); Assert.AreEqual("Current stores", loadout); Assert.AreEqual("Armor Piercing", belt);
                Assert.AreEqual("Su25VVS", host.Player.SelectedAircraft); Assert.AreEqual("Next stores", host.Player.SelectedLoadout);
                host.Session.RestoreAircraftOnJoin = false; // Parent verifies actual native restoration before this boundary.
                host.Inputs.ResetPeer(2); host.Pending.Add((2, 9)); // Verified returning-entry stream boundary.
                host.Send(1, Pose(2, 150));
                Assert.AreEqual(150, host.Actor.Motion.PosX); Assert.AreEqual(2u, host.Actor.Motion.SequenceNumber);
                Assert.IsFalse(host.Pending.Contains((2, 9))); AssertCurrentStores(host.Actor);
                Assert.AreEqual(9u, host.Player.LifeId); Assert.AreEqual(3, host.Player.Kills); Assert.AreEqual(5, host.Player.Deaths);
            }
        }

        [Test]
        public void NextHostIssuedLife_UsesQueuedSelection_StillRejectsPreviousAircraftAsFirstAdmission()
        {
            using (var host = new Host())
            {
                host.Player.SelectedAircraft = "Su25VVS"; host.Player.SelectedLoadout = "Next stores";
                var previous = host.Canonical;
                host.Session.EndPlayerLife(2); Assert.AreEqual(10u, host.Session.BeginPlayerLife(2));
                Assert.IsTrue(SpawnManager.TryResolveAircraftSelection(host.Session, previous, out var type, out var loadout, out var belt));
                Assert.AreEqual("Su25VVS", type); Assert.AreEqual("Next stores", loadout); Assert.IsNull(belt);
                var oldType = Pose(1);
                Assert.IsFalse(NativeWorldReplication.TrySelectAircraftState(previous, host.Player, Scope, 10, ref oldType, out _));
                var nextType = Pose(1, type: "Su25VVS");
                Assert.IsTrue(NativeWorldReplication.TrySelectAircraftState(previous, host.Player, Scope, 10, ref nextType, out var actor));
                Assert.AreEqual("Next stores", actor.Loadout); Assert.AreEqual(1u, actor.LoadoutEpoch);
                Assert.AreEqual("", actor.AmmoBelt); Assert.AreEqual(-1, actor.AmmoBeltCursor);
                Assert.IsFalse(actor.BeltOnlyEpoch); Assert.IsEmpty(actor.Stores);
                AssertCurrentStores(WorldActorState.Deserialize(previous.Payload));
            }
        }

        [Test]
        public void InvalidFirstAdmissionCannotBypassSelectedAircraftOrHostIssuedLife()
        {
            using (var host = new Host())
            {
                var mismatch = Pose(1, type: "Su25VVS");
                Assert.IsFalse(NativeWorldReplication.TrySelectAircraftState(null, host.Player, Scope, 9, ref mismatch, out _));
                var selected = Pose(1);
                Assert.IsFalse(NativeWorldReplication.TrySelectAircraftState(null, host.Player, Scope, 8, ref selected, out _));
                Assert.IsFalse(NativeWorldReplication.TrySelectAircraftState(null, host.Player, Scope, 0, ref selected, out _));
                Assert.IsTrue(NativeWorldReplication.TrySelectAircraftState(null, host.Player, Scope, 9, ref selected, out var actor));
                Assert.AreEqual("Current stores", actor.Loadout); Assert.AreEqual(4u, actor.LoadoutEpoch);
            }
        }

        [Test]
        public void CanonicalFlightIdentity_DoesNotWeakenLossReorderingOrScopeLifeBarriers()
        {
            using (var host = new Host())
            {
                host.Player.SelectedAircraft = "Su25VVS";
                host.Send(3, Pose(10.3f, 160)); // Missing poses 1/2 never block newer flight state.
                uint accepted = host.Canonical.Version;
                host.Send(3, Pose(10.4f, 180)); host.Send(2, Pose(10.2f, 140));
                host.Send(4, Pose(10.4f, 180), life: 8);
                host.Send(4, Pose(10.4f, 180), scope: new WorldScope(42, 6));
                Assert.AreEqual(accepted, host.Canonical.Version);
                host.Send(4, Pose(10.3f, 180)); // Fresh command sequence with old simulation timestamp.
                Assert.AreEqual(accepted, host.Canonical.Version);
                host.Send(5, Pose(10.5f, 200));
                Assert.AreEqual(accepted + 1, host.Canonical.Version); Assert.AreEqual(200, host.Actor.Motion.PosX);
                AssertCurrentStores(host.Actor);
            }
        }

        [TestCase("missing"), TestCase("scope"), TestCase("life"), TestCase("owner"), TestCase("dead"), TestCase("damage")]
        public void ReturningSpawnCannotUseQueuedSelectionWhenCanonicalStateIsMissingOrInvalid(string invalid)
        {
            using (var host = new Host())
            {
                host.Session.RestoreAircraftOnJoin = true;
                host.Player.SelectedAircraft = "Su25VVS"; host.Player.SelectedLoadout = "Next stores";
                var actor = CurrentActor(); if (invalid == "dead") actor.Alive = false;
                var record = invalid == "missing" ? null : Record(actor,
                    scope: invalid == "scope" ? new WorldScope(42, 6) : Scope,
                    life: invalid == "life" ? 8u : 9u, owner: invalid == "owner" ? 3UL : 2UL,
                    kind: invalid == "damage" ? WorldObjectKind.Damage : WorldObjectKind.Aircraft);
                Assert.IsFalse(SpawnManager.TryResolveAircraftSelection(host.Session, record, out _, out _, out _));
                Assert.AreEqual("Su25VVS", host.Player.SelectedAircraft); Assert.AreEqual("Next stores", host.Player.SelectedLoadout);
                Assert.AreEqual(9u, host.Player.LifeId); AssertCurrentStores(host.Actor);
            }
        }

        [Test]
        public void ValidatedRearmAndFailedNativeRepair_RetainQueuedChoiceAndCanonicalEpoch()
        {
            using (var host = new Host())
            {
                host.Player.SelectedAircraft = "Su25VVS"; host.Player.SelectedLoadout = "Next stores";
                NativeWorldReplication.WithActiveAircraftSelection(host.Player, "AV8B", "Current stores", () => {
                    Assert.AreEqual("AV8B", host.Player.SelectedAircraft, "rearm validates against the currently flying native type");
                    // Successful native rearm boundary: AcceptRearm mutates the
                    // current actor and epoch. Those changes survive the wrapper.
                    host.Player.SelectedLoadout = "Rearmed stores"; host.Player.LoadoutEpoch++;
                    var state = host.Actor; state.Loadout = "Rearmed stores"; state.LoadoutEpoch = host.Player.LoadoutEpoch;
                    host.States.World.Update(host.Id, state.Serialize());
                });
                Assert.AreEqual("Next stores", host.Player.SelectedLoadout); Assert.AreEqual(5u, host.Player.LoadoutEpoch);
                Assert.AreEqual("Rearmed stores", host.Actor.Loadout); Assert.AreEqual(5u, host.Actor.LoadoutEpoch);
                Assert.Throws<InvalidOperationException>(() => NativeWorldReplication.WithActiveAircraftSelection(host.Player,
                    "AV8B", "Rearmed stores", () => { throw new InvalidOperationException("native replica missing a dependency"); }));
                Assert.AreEqual("Su25VVS", host.Player.SelectedAircraft); Assert.AreEqual("Next stores", host.Player.SelectedLoadout);
                Assert.AreEqual(5u, host.Player.LoadoutEpoch);
            }
        }
    }
}
