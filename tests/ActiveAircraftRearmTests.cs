using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security;
using Falcon;
using Falcon.Stores;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class ActiveAircraftRearmTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);
        private Dictionary<string, Dictionary<string, Loadout>> _savedCatalog;

        [SetUp]
        public void LoadNativeCatalogNames()
        {
            _savedCatalog = GameDataLoadouts.AircraftToLoadouts;
            // Actual stock 0.18.2.1T StreamingAssets/Data/Loadouts entries.
            // Exercise the native IsLoadoutOnAircraft lookup, not a fake approval.
            GameDataLoadouts.AircraftToLoadouts = new Dictionary<string, Dictionary<string, Loadout>> {
                ["AV8B"] = Catalog("Clean", "Dogfight", "Air Superiority", "Strike", "Base Attack",
                    "Close Air Support", "Ranged Anti-Tank", "Endurance", "Light Attack", "High Drag Bombs", "Convoy Attack"),
                ["F4E"] = Catalog("Clean", "Dogfight", "Strike", "Defense", "Air Superiority") };
        }

        [TearDown]
        public void RestoreNativeCatalog() => GameDataLoadouts.AircraftToLoadouts = _savedCatalog;

        private static Dictionary<string, Loadout> Catalog(params string[] names)
        {
            var result = new Dictionary<string, Loadout>();
            foreach (string name in names) result.Add(name, new Loadout { Name = name });
            return result;
        }

        private sealed class Flight : IDisposable
        {
            internal readonly GameSession Session;
            internal readonly ReplicatedWorld World = new ReplicatedWorld(true, Scope);
            internal readonly WorldInputGate Gate;
            internal readonly ulong Id;
            internal PlayerInfo Player => Session.GetPlayer(2);
            internal WorldRecord Record => World.Objects[Id];
            internal WorldActorState Actor => WorldActorState.Deserialize(Record.Payload);

            internal Flight()
            {
                Session = new GameSession(true) { SessionId = Scope.Session, MatchId = Scope.Match, LocalPeerId = 1 };
                var player = Session.AddPlayer(2, "Pilot");
                player.LifeId = 9; player.IsAlive = true; player.LoadoutEpoch = 4;
                player.SelectedAircraft = "AV8B"; player.SelectedLoadout = "Air Superiority";
                foreach (var state in new[] { GameState.HostingLobby, GameState.Loading, GameState.Spawning, GameState.InGame })
                    Assert.IsTrue(Session.StateMachine.TryTransition(state));
                Gate = new WorldInputGate(Session, Scope);
                Id = World.Create(WorldObjectKind.Aircraft, 2, 9, "AV8B", new WorldActorState {
                    Motion = new AircraftStatePacket { PlayerId = 2, AircraftType = "AV8B", RotW = 1, IsWeightOnWheels = true },
                    Alive = true, LoadoutEpoch = 4, Loadout = "Air Superiority", GunAmmo = 37,
                    Flares = 11, Chaff = 6, AmmoBelt = "Mixed", AmmoBeltCursor = 7,
                    Stores = new[] { new WorldStoreSlot { Station = 1, Type = "AIM9L", Count = 1 } } }.Serialize()).Id;
            }

            internal WorldInput Input(uint sequence = 1) => new WorldInput { Scope = Scope, Life = Player.LifeId, LoadoutEpoch = Player.LoadoutEpoch,
                Kind = WorldInputKind.Rearm, Sequence = sequence, HostTime = 10 };

            internal WorldInputRejection Validate(AmmoBeltRearmRequest request, WorldInput input = null,
                WorldRecord record = null, string nativeAircraft = "AV8B", bool atAirfield = true)
            {
                input = input ?? Input(); input.Payload = request.Serialize();
                // Wire deserialization is shared with the real handler.
                return NativeWorldReplication.ValidateRearm(Scope, 2, Player, record ?? Record, input,
                    AmmoBeltRearmRequest.Deserialize(input.Payload), nativeAircraft, atAirfield, out _);
            }

            internal void AcceptSelection(AmmoBeltRearmRequest request)
            {
                Assert.AreEqual(WorldInputRejection.None, Validate(request));
                var actor = Actor;
                // Native belt creation/installation and Stores.LoadLoadout must
                // succeed before the real handler reaches this production commit.
                // They are deliberately not simulated or claimed as native tests.
                NativeWorldReplication.ApplyAcceptedRearmSelection(Player, Record.Archetype, actor, request);
                World.Update(Id, actor.Serialize());
            }

            public void Dispose() => Session.Dispose();
        }

        private sealed class Replica : IDisposable
        {
            private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            internal readonly GameSession Session = new GameSession(false) { SessionId = Scope.Session,
                MatchId = Scope.Match, LocalPeerId = 2 };
            internal readonly ReplicatedWorld World = new ReplicatedWorld(false, Scope);
            internal readonly NativeWorldReplication Adapter;
            internal PlayerInfo Player => Session.GetLocalPlayer();

            internal Replica()
            {
                var player = Session.AddPlayer(2, "Pilot");
                player.LifeId = 9; player.IsAlive = true; player.LoadoutEpoch = 4;
                player.SelectedAircraft = "AV8B"; player.SelectedLoadout = "Air Superiority";
                Adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                typeof(NativeWorldReplication).GetField("_session", Private).SetValue(Adapter, Session);
                var views = typeof(NativeWorldReplication).GetField("_views", Private);
                views.SetValue(Adapter, Activator.CreateInstance(views.FieldType));
                typeof(NativeWorldReplication).GetField("_viewSchedule", Private).SetValue(Adapter, new NativeViewSchedule());
                // The actual replica record-ingress adapter runs. No native body
                // exists, so observing committed metadata cannot complete catch-up.
                World.Changed += (Action<WorldRecord>)Delegate.CreateDelegate(typeof(Action<WorldRecord>),
                    Adapter, typeof(NativeWorldReplication).GetMethod("OnRecord", Private));
            }

            internal bool Accept(WorldRecord record)
            {
                try { return World.Accept(record); }
                catch (TypeInitializationException ex) when (ex.TypeName == "UnityEngine.Object"
                    && ex.InnerException is SecurityException && ex.StackTrace.Contains("UnityEngine.Object.op_Equality"))
                {
                    // OnRecord has observed metadata and stored the new view.
                    // Its following native null check needs the Unity runtime,
                    // which the NUnit process deliberately does not provide.
                    Assert.AreSame(record, World.Objects[record.Id]);
                    return true;
                }
            }

            internal void AssertNativeApplicationPending(ulong id)
            {
                var views = (System.Collections.IDictionary)typeof(NativeWorldReplication).GetField("_views", Private).GetValue(Adapter);
                object view = views[id];
                Assert.AreEqual(0u, view.GetType().GetField("AppliedVersion", Private).GetValue(view));
                Assert.IsNull(view.GetType().GetField("Native", Private).GetValue(view));
                Assert.AreEqual(4u, Player.LoadoutEpoch, "metadata observation cannot acknowledge native rearm application");
            }

            public void Dispose() => Session.Dispose();
        }

        private static AmmoBeltRearmRequest Rearm(string name = "Ranged Anti-Tank", bool beltOnly = false)
            => new AmmoBeltRearmRequest { Loadout = name, Belt = "Mixed", BeltOnly = beltOnly };

        [Test]
        public void QueuedF4e_DoesNotAuthorizeDefenseOrRejectNativeAv8bRangedAntiTank()
        {
            using (var flight = new Flight())
            {
                flight.Player.SelectedAircraft = "F4E"; flight.Player.SelectedLoadout = "Defense";
                Assert.IsTrue(GameDataLoadouts.IsLoadoutOnAircraft("AV8B", "Ranged Anti-Tank"));
                Assert.IsFalse(GameDataLoadouts.IsLoadoutOnAircraft("F4E", "Ranged Anti-Tank"));
                Assert.IsFalse(GameDataLoadouts.IsLoadoutOnAircraft("AV8B", "Defense"));
                Assert.IsTrue(GameDataLoadouts.IsLoadoutOnAircraft("F4E", "Defense"));
                Assert.AreEqual(WorldInputRejection.Invalid, flight.Validate(Rearm("Defense")));
                flight.AcceptSelection(Rearm());
                Assert.AreEqual("F4E", flight.Player.SelectedAircraft); Assert.AreEqual("Defense", flight.Player.SelectedLoadout);
                Assert.AreEqual("Ranged Anti-Tank", flight.Actor.Loadout);
                Assert.AreEqual(5u, flight.Player.LoadoutEpoch); Assert.AreEqual(5u, flight.Actor.LoadoutEpoch);
                Assert.AreEqual(9u, flight.Record.Life); Assert.AreEqual("AV8B", flight.Record.Archetype);
            }
        }

        [TestCase("Air Superiority", "Ranged Anti-Tank")]
        [TestCase("Strike", "Strike")]
        public void NormalRearmUpdatesFutureDefault_SeparateSameAircraftChoiceSurvives(string queued, string expected)
        {
            using (var flight = new Flight())
            {
                flight.Player.SelectedLoadout = queued;
                flight.AcceptSelection(Rearm());
                Assert.AreEqual(expected, flight.Player.SelectedLoadout);
                Assert.AreEqual("Ranged Anti-Tank", flight.Actor.Loadout);
                Assert.IsFalse(flight.Actor.BeltOnlyEpoch);
            }
        }

        [TestCase("F4E"), TestCase(null), TestCase("")]
        public void MissingOrWrongNativeAircraftCannotRearmCanonicalAv8b(string nativeAircraft)
        {
            using (var flight = new Flight())
            {
                Assert.AreEqual(WorldInputRejection.NotReady, flight.Validate(Rearm(), nativeAircraft: nativeAircraft));
                Assert.AreEqual(1u, flight.Record.Version); Assert.AreEqual(4u, flight.Player.LoadoutEpoch);
            }
        }

        [TestCase("airborne"), TestCase("speed"), TestCase("vertical-speed"), TestCase("throttle"), TestCase("away")]
        public void QueuedChoiceCannotBypassNativeRunwayEligibility(string reason)
        {
            using (var flight = new Flight())
            {
                var actor = flight.Actor;
                if (reason == "airborne") actor.Motion.IsWeightOnWheels = false;
                if (reason == "speed") actor.Motion.VelX = 1;
                if (reason == "vertical-speed") actor.Motion.VelY = -1;
                if (reason == "throttle") actor.Motion.Throttle = .05f;
                flight.World.Update(flight.Id, actor.Serialize());
                Assert.AreEqual(WorldInputRejection.Invalid, flight.Validate(Rearm(), atAirfield: reason != "away"));
                Assert.AreEqual(4u, flight.Player.LoadoutEpoch); Assert.AreEqual("Air Superiority", flight.Actor.Loadout);
            }
        }

        [TestCase("input-session"), TestCase("input-match"), TestCase("record-scope"), TestCase("record-life")]
        [TestCase("input-life"), TestCase("input-epoch"), TestCase("actor-epoch"), TestCase("record-owner")]
        [TestCase("record-kind"), TestCase("actor-owner"), TestCase("actor-dead"), TestCase("player-dead")]
        [TestCase("respawning"), TestCase("overflow")]
        public void CanonicalRearmRequiresExactScopeLifeOwnerEpochAndLivingAircraft(string reason)
        {
            using (var flight = new Flight())
            {
                var input = flight.Input(); var old = flight.Record; var actor = flight.Actor;
                if (reason == "input-session") input.Scope = new WorldScope(41, 7);
                if (reason == "input-match") input.Scope = new WorldScope(42, 6);
                if (reason == "input-life") input.Life = 8;
                if (reason == "input-epoch") input.LoadoutEpoch = 3;
                if (reason == "actor-epoch") actor.LoadoutEpoch = 3;
                if (reason == "actor-owner") actor.Motion.PlayerId = 3;
                if (reason == "actor-dead") actor.Alive = false;
                if (reason == "player-dead") flight.Player.IsAlive = false;
                if (reason == "respawning") flight.Player.IsAwaitingRespawn = true;
                if (reason == "overflow") actor.LoadoutEpoch = input.LoadoutEpoch = flight.Player.LoadoutEpoch = uint.MaxValue;
                var record = new WorldRecord(reason == "record-scope" ? new WorldScope(42, 6) : Scope,
                    old.Id, old.Version, reason == "record-kind" ? WorldObjectKind.Damage : WorldObjectKind.Aircraft,
                    reason == "record-owner" ? 3UL : 2UL, reason == "record-life" ? 8u : 9u, "AV8B", actor.Serialize());
                Assert.AreNotEqual(WorldInputRejection.None, flight.Validate(Rearm(), input, record));
                Assert.AreEqual(1u, flight.Record.Version); Assert.AreEqual("Air Superiority", flight.Player.SelectedLoadout);
            }
        }

        [Test]
        public void BeltOnlyCommitPreservesDepletedAmmoStoresQueuedChoiceAndReplicaRecoveryWithoutRefill()
        {
            using (var flight = new Flight())
            {
                var actor = flight.Actor; actor.GunAmmo = 0; actor.Stores[0].Count = 0;
                flight.World.Update(flight.Id, actor.Serialize());
                flight.Player.SelectedAircraft = "F4E"; flight.Player.SelectedLoadout = "Defense";
                Assert.AreEqual(WorldInputRejection.Invalid, flight.Validate(Rearm("Defense", true)));
                flight.AcceptSelection(Rearm("Air Superiority", true));
                var replica = new ReplicatedWorld(false, Scope);
                Assert.IsTrue(replica.Accept(flight.Record));
                var repaired = WorldActorState.Deserialize(replica.Objects[flight.Id].Payload);
                Assert.IsTrue(repaired.BeltOnlyEpoch, "ApplyStores uses this canonical flag to prohibit epoch refills");
                Assert.AreEqual(0, repaired.GunAmmo); Assert.AreEqual(0, repaired.Stores[0].Count);
                Assert.AreEqual(11, repaired.Flares); Assert.AreEqual(6, repaired.Chaff);
                Assert.AreEqual("Defense", flight.Player.SelectedLoadout); Assert.AreEqual(5u, repaired.LoadoutEpoch);
                Assert.AreEqual(0, AmmoBeltState.RearmCursor(actor, "Mixed", true));
                Assert.AreEqual(7, AmmoBeltState.RearmCursor(actor, "Mixed", false));
            }
        }

        [Test]
        public void LossReorderingDuplicatesAndOldEpochCannotUndoAcceptedSelection()
        {
            using (var flight = new Flight())
            {
                var replica = new ReplicatedWorld(false, Scope); var previous = flight.Record;
                Assert.IsTrue(replica.Accept(previous));
                var input = flight.Input(3); input.Payload = Rearm().Serialize(); // Requests 1/2 were lost.
                Assert.AreEqual(WorldInputRejection.None, flight.Gate.Accept(2, input, 10));
                flight.AcceptSelection(Rearm());
                Assert.AreEqual(WorldInputRejection.Loadout, flight.Gate.Accept(2, input, 10));
                Assert.AreEqual(WorldInputRejection.Loadout, flight.Validate(Rearm(), input));
                Assert.IsTrue(replica.Accept(flight.Record)); Assert.IsFalse(replica.Accept(previous));
                var next = flight.Input(4); next.LoadoutEpoch = 5; next.Payload = Rearm().Serialize();
                Assert.AreEqual(WorldInputRejection.None, flight.Gate.Accept(2, next, 10));
                Assert.AreEqual(WorldInputRejection.Duplicate, flight.Gate.Accept(2, next, 10));
                Assert.AreEqual("Ranged Anti-Tank", WorldActorState.Deserialize(replica.Objects[flight.Id].Payload).Loadout);
            }
        }

        [TestCase("AV8B", "Air Superiority", "Ranged Anti-Tank")]
        [TestCase("AV8B", "Strike", "Strike")]
        [TestCase("F4E", "Defense", "Defense")]
        public void ActualReplicaIngressFollowsHostDefaultWithoutClobberingQueuedChoiceOrCompletingNativeApply(
            string selectedAircraft, string selectedLoadout, string expected)
        {
            using (var flight = new Flight())
            using (var replica = new Replica())
            {
                Assert.IsTrue(replica.Accept(flight.Record));
                replica.Player.SelectedAircraft = selectedAircraft; replica.Player.SelectedLoadout = selectedLoadout;
                flight.AcceptSelection(Rearm());
                Assert.IsTrue(replica.Accept(flight.Record));
                Assert.AreEqual(selectedAircraft, replica.Player.SelectedAircraft); Assert.AreEqual(expected, replica.Player.SelectedLoadout);
                Assert.AreEqual("Ranged Anti-Tank", WorldActorState.Deserialize(replica.World.Objects[flight.Id].Payload).Loadout);
                replica.AssertNativeApplicationPending(flight.Id);
            }
        }

        [Test]
        public void ActualReplicaIngress_CanonicalRearmUpdatesOwnerDefaultBeforeNativeApply()
        {
            using (var flight = new Flight())
            using (var replica = new Replica())
            {
                Assert.IsTrue(replica.Accept(flight.Record));
                // Authoritative snapshot boundary: the host has committed a
                // real rearm. This fixture does not simulate native acceptance.
                // It can run unchanged against the original frozen plugin DLL.
                var accepted = flight.Actor; accepted.Loadout = "Ranged Anti-Tank"; accepted.LoadoutEpoch = 5;
                var current = flight.World.Update(flight.Id, accepted.Serialize());
                Assert.IsTrue(replica.Accept(current));
                Assert.AreEqual("Ranged Anti-Tank", replica.Player.SelectedLoadout);
                replica.AssertNativeApplicationPending(flight.Id);
            }
        }

        [Test]
        public void LostFullRearmSnapshot_LaterBeltOnlySnapshotStillRepairsFutureDefaultWithoutRequestingRefill()
        {
            using (var flight = new Flight())
            using (var replica = new Replica())
            {
                var before = flight.Record;
                Assert.IsTrue(replica.Accept(before));
                flight.AcceptSelection(Rearm()); // Full rearm snapshot is lost.
                flight.AcceptSelection(Rearm("Ranged Anti-Tank", true));
                Assert.IsTrue(replica.Accept(flight.Record));
                Assert.IsFalse(replica.Accept(before));
                var repaired = WorldActorState.Deserialize(replica.World.Objects[flight.Id].Payload);
                Assert.AreEqual("Ranged Anti-Tank", replica.Player.SelectedLoadout);
                Assert.IsTrue(repaired.BeltOnlyEpoch); Assert.AreEqual(6u, repaired.LoadoutEpoch);
                Assert.AreEqual(37, repaired.GunAmmo); Assert.AreEqual(1, repaired.Stores[0].Count);
                replica.AssertNativeApplicationPending(flight.Id);
            }
        }

        [TestCase("same-epoch"), TestCase("life"), TestCase("scope"), TestCase("owner")]
        [TestCase("id"), TestCase("kind"), TestCase("dead"), TestCase("old-version")]
        public void ObservedRearmCannotChangePreferenceAcrossIdentityOrEpochBoundaries(string reason)
        {
            using (var flight = new Flight())
            using (var replica = new Replica())
            {
                var previous = flight.Record; var actor = flight.Actor;
                actor.Loadout = "Ranged Anti-Tank"; actor.LoadoutEpoch = reason == "same-epoch" ? 4u : 5u;
                if (reason == "dead") actor.Alive = false;
                var current = new WorldRecord(reason == "scope" ? new WorldScope(42, 6) : Scope,
                    reason == "id" ? 2UL : previous.Id, reason == "old-version" ? previous.Version : previous.Version + 1,
                    reason == "kind" ? WorldObjectKind.Damage : WorldObjectKind.Aircraft,
                    reason == "owner" ? 3UL : 2UL, reason == "life" ? 10u : 9u, "AV8B", actor.Serialize());
                NativeWorldReplication.ObserveRearmSelection(replica.Player, previous, current);
                Assert.AreEqual("Air Superiority", replica.Player.SelectedLoadout); Assert.AreEqual(4u, replica.Player.LoadoutEpoch);
            }
        }
    }
}
