using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx.Logging;
using Falcon.UniversalAircraft;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class InputCompletionCoverageTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private static void Set(object target, string name, object value)
            => target.GetType().GetField(name, Private).SetValue(target, value);
        private static object Call(object target, string name, params object[] args)
            => target.GetType().GetMethod(name, Private).Invoke(target, args);

        // Runs the production channel/gate, wire codecs, actor publication and
        // budget prerequisites. The native weapon call is the explicit boundary:
        // successful consumption updates canonical native-readback values here.
        // No Unity construction, game process or shared build output is used.
        private sealed class Endpoint : IDisposable
        {
            internal readonly GameSession Session;
            internal readonly ConnectionManager Connection;
            internal readonly WorldInputChannel Inputs;
            internal readonly WorldSyncChannel States;
            internal readonly NativeWorldReplication Adapter;
            internal double Now = 100;
            internal int Handled;
            internal bool Refuse, Throw;
            internal ulong ActorId = 1;
            internal WorldRecord Record => States.World.Objects[ActorId];
            internal WorldActorState Actor => WorldActorState.Deserialize(Record.Payload);
            internal PlayerInfo Player => Session.GetLocalPlayer();

            internal Endpoint(bool host)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("InputCompletion"));
                Session = new GameSession(host) { SessionId = Scope.Session, MatchId = Scope.Match, LocalPeerId = 2 };
                var player = Session.AddPlayer(2, "Pilot");
                player.LifeId = 9; player.LoadoutEpoch = 4; player.IsAlive = true;
                player.ParticipatedMatch = 7; player.AwaitingFirstAircraft = false;
                foreach (var phase in new[] { host ? GameState.HostingLobby : GameState.ClientLobby,
                    GameState.Loading, GameState.Spawning, GameState.InGame }) Session.StateMachine.TryTransition(phase);
                Connection = new ConnectionManager(new FakeNetworkHarness().CreateHost(2));
                Inputs = new WorldInputChannel(Session, Connection, Scope, () => Now);
                States = new WorldSyncChannel(Session, Connection, Scope, () => Now);
                Adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                Set(Adapter, "_session", Session); Set(Adapter, "_inputs", Inputs); Set(Adapter, "_states", States);
                Set(Adapter, "_localAircraft", new Func<UniAircraft>(() => null));
                Set(Adapter, "_playerObjects", new Dictionary<ulong, ulong> { [2] = ActorId });
                Set(Adapter, "_nativeInputCoverage", new NativeInputCoverage());
                Set(Adapter, "_viewSchedule", new NativeViewSchedule());
                foreach (string name in new[] { "_views", "_predictedBullets", "_predictedCountermeasures", "_predictedMunitions",
                    "_munitions", "_munitionBodies", "_restoringActors" })
                    Set(Adapter, name, Activator.CreateInstance(typeof(NativeWorldReplication).GetField(name, Private).FieldType));
                if (host)
                {
                    ActorId = States.World.Create(WorldObjectKind.Aircraft, 2, 9, "AV8B", new WorldActorState {
                        Alive = true, LoadoutEpoch = 4, Loadout = "Current", GunAmmo = 100, Flares = 100, Chaff = 100,
                        Stores = new[] { new WorldStoreSlot { Station = 1, Type = "AIM9", Count = 100 } },
                        Motion = new AircraftStatePacket { PlayerId = 2, AircraftType = "AV8B", RotW = 1 }
                    }.Serialize()).Id;
                    Inputs.Command += Consume;
                    Inputs.CoverageChanged += (peer, input) => Call(Adapter, "PublishAircraftInputCoverage", peer, input);
                }
                else
                {
                    Set(Inputs, "_clockKnown", true); Set(Inputs, "_lastClockReply", Now);
                    Inputs.Rejected += result => Call(Adapter, "OnCombatRejected", result);
                }
            }

            private void Consume(ulong peer, WorldInput input)
            {
                Handled++;
                if (Throw) throw new InvalidOperationException("native boundary failure");
                if (Refuse) { Inputs.Reject(peer, input, WorldInputRejection.NoAmmo); return; }
                var actor = Actor;
                if (input.Kind == WorldInputKind.GunShot) actor.GunAmmo--;
                if (input.Kind == WorldInputKind.Countermeasure) actor.Flares--;
                if (input.Kind == WorldInputKind.MunitionRelease) actor.Stores[0].Count--;
                if (input.Kind == WorldInputKind.Rearm)
                    NativeWorldReplication.ApplyAcceptedRearmSelection(Player, "AV8B", actor,
                        new AmmoBeltRearmRequest { Loadout = "Current", BeltOnly = true });
                States.World.Update(ActorId, actor.Serialize());
            }

            internal void Send(WorldInputKind kind, uint sequence, double? time = null, uint life = 9, uint epoch = 4)
            {
                var frame = WorldCodec.Input(new WorldInput { Scope = Scope, Life = life, LoadoutEpoch = epoch,
                    Kind = kind, Sequence = sequence, HostTime = time ?? Now, Payload = new byte[] { 1 } });
                Call(Inputs, "ProcessInput", 2UL, WorldCodec.ReadInput(frame));
            }

            internal void Install(WorldRecord record)
            {
                Connection.Router.Route(1, WorldCodec.Record(record));
                Call(Adapter, "ObserveAuthoritativeInputCoverage", record);
            }
            internal bool Satisfied(WorldActorState actor) => (bool)Call(Adapter, "IsAircraftInputCoverageSatisfied", 2UL, actor);
            internal uint Prefix(WorldInputKind kind) => kind == WorldInputKind.GunShot ? Actor.GunInputSequence
                : kind == WorldInputKind.Countermeasure ? Actor.CountermeasureInputSequence : Actor.ReleaseInputSequence;
            internal int Budget(WorldInputKind kind) => kind == WorldInputKind.GunShot ? Actor.GunAmmo
                : kind == WorldInputKind.Countermeasure ? Actor.Flares : Actor.Stores[0].Count;

            internal IDictionary Predictions(WorldInputKind kind) => (IDictionary)typeof(NativeWorldReplication).GetField(
                kind == WorldInputKind.GunShot ? "_predictedBullets" : kind == WorldInputKind.Countermeasure
                    ? "_predictedCountermeasures" : "_predictedMunitions", Private).GetValue(Adapter);
            internal void Predict(WorldInputKind kind, uint sequence)
            {
                var dictionary = Predictions(kind);
                var body = Activator.CreateInstance(dictionary.GetType().GetGenericArguments()[1], true);
                Set(body, "Life", Player.LifeId);
                Set(body, "State", new WorldMotionState { Request = sequence, Epoch = Player.LoadoutEpoch, Lifetime = 20 });
                if (kind == WorldInputKind.Countermeasure) Set(body, "Flare", true);
                dictionary[sequence] = body;
            }
            internal void Confirm(WorldInputKind kind, uint sequence, uint epoch = 4, uint life = 9)
            {
                var type = kind == WorldInputKind.GunShot ? WorldObjectKind.Bullet
                    : kind == WorldInputKind.Countermeasure ? WorldObjectKind.Countermeasure : WorldObjectKind.Munition;
                var record = new WorldRecord(Scope, 1000 + sequence, 1, type, 2, life, "AIM9",
                    new WorldMotionState { Source = 1, Request = sequence, Epoch = epoch, Lifetime = 20 }.Serialize(), Now);
                Call(Adapter, "ObserveAuthoritativeInputCoverage", record);
                // Confirmation projection is separately tested by the extracted
                // native fixture; remove the matching presentation at this boundary.
                if (Predictions(kind).Contains(sequence)) Predictions(kind).Remove(sequence);
            }
            internal int ExpectedGun(WorldActorState actor)
            {
                object[] arguments = { 2UL, actor, 0, 0, 0 };
                Call(Adapter, "ExpectedAmmo", arguments);
                return (int)arguments[2];
            }
            public void Dispose() { Inputs.Dispose(); States.Dispose(); Connection.Dispose(); Session.Dispose(); }
        }

        [TestCase((byte)WorldInputKind.GunShot), TestCase((byte)WorldInputKind.Countermeasure), TestCase((byte)WorldInputKind.MunitionRelease)]
        public void SecondBeforeFirst_DoesNotCoverTheHole_AndSettlesWithoutFurtherShots(byte value)
        {
            var kind = (WorldInputKind)value;
            using (var host = new Endpoint(true)) using (var owner = new Endpoint(false))
            {
                owner.Predict(kind, 1); owner.Predict(kind, 2);
                host.Send(kind, 2); owner.Confirm(kind, 2); owner.Install(host.Record);
                Assert.AreEqual(0u, host.Prefix(kind)); Assert.AreEqual(99, host.Budget(kind));
                Assert.IsFalse(owner.Satisfied(host.Actor), "cannot refill the missing request's predicted debit");
                if (kind == WorldInputKind.GunShot) Assert.AreEqual(98, owner.ExpectedGun(host.Actor));
                host.Send(kind, 1); owner.Install(host.Record);
                Assert.AreEqual(2u, host.Prefix(kind)); Assert.AreEqual(98, host.Budget(kind));
                Assert.IsTrue(owner.Satisfied(host.Actor));
                owner.Confirm(kind, 1); owner.Confirm(kind, 2); // reverse/duplicate authoritative delivery
                Assert.IsTrue(owner.Satisfied(host.Actor));
                host.Send(kind, 1); Assert.AreEqual(2, host.Handled); Assert.AreEqual(98, host.Budget(kind));
            }
        }

        [TestCase((byte)WorldInputKind.GunShot), TestCase((byte)WorldInputKind.Countermeasure), TestCase((byte)WorldInputKind.MunitionRelease)]
        public void IdleHoleSealingPublishesAndPermanentlyRefusesLateInput(byte value)
        {
            var kind = (WorldInputKind)value;
            using (var host = new Endpoint(true)) using (var owner = new Endpoint(false))
            {
                host.Now = 0; host.Send(kind, 2); owner.Confirm(kind, 2);
                host.Now = WorldInputGate.CompletionWait; host.Inputs.Update();
                Assert.AreEqual(0u, host.Prefix(kind), "strict age boundary still permits the missing request");
                host.Now += .0001; host.Inputs.Update(); owner.Install(host.Record);
                Assert.AreEqual(2u, host.Prefix(kind)); Assert.IsTrue(owner.Satisfied(host.Actor));
                host.Send(kind, 1); Assert.AreEqual(1, host.Handled); Assert.AreEqual(99, host.Budget(kind));
                Assert.AreEqual(2u, host.Prefix(kind));
            }
        }

        [TestCase(false), TestCase(true)]
        public void RefusedOlderRequestCompletesPrefix_IncludingBeforeHandlerExpiry(bool expired)
        {
            using (var host = new Endpoint(true)) using (var owner = new Endpoint(false))
            {
                host.Send(WorldInputKind.GunShot, 2); owner.Confirm(WorldInputKind.GunShot, 2);
                host.Refuse = !expired;
                host.Send(WorldInputKind.GunShot, 1, expired ? 98 : 100);
                Assert.AreEqual(expired ? 1 : 2, host.Handled);
                Assert.AreEqual(2u, host.Actor.GunInputSequence); Assert.AreEqual(99, host.Actor.GunAmmo);
                Assert.IsTrue(owner.Satisfied(host.Actor));
                host.Refuse = false; host.Send(WorldInputKind.GunShot, 1);
                Assert.AreEqual(99, host.Actor.GunAmmo, "a refused decision cannot later mutate the same canonical budget");
            }
        }

        [Test]
        public void FutureTimeRejectionIsTerminalUntilASeparateRequest_WithoutConsumingAnotherLifeOrEpoch()
        {
            using (var host = new Endpoint(true))
            {
                host.Send(WorldInputKind.GunShot, 1, 101);
                Assert.AreEqual(1u, host.Actor.GunInputSequence); Assert.AreEqual(0, host.Handled);
                host.Now = 101; host.Send(WorldInputKind.GunShot, 1, 101);
                Assert.AreEqual(0, host.Handled);
                host.Send(WorldInputKind.GunShot, 2, life: 8); host.Send(WorldInputKind.GunShot, 2, epoch: 3);
                Assert.AreEqual(1u, host.Actor.GunInputSequence);
                host.Send(WorldInputKind.GunShot, 2); Assert.AreEqual(1, host.Handled);
            }
        }

        [Test]
        public void AcceptedRearmSealsOldHoles_AndTheFirstNewShotCompletesWithoutFurtherTraffic()
        {
            using (var host = new Endpoint(true)) using (var owner = new Endpoint(false))
            {
                host.Send(WorldInputKind.GunShot, 2); host.Send(WorldInputKind.Rearm, 1);
                Assert.AreEqual(5u, host.Player.LoadoutEpoch); Assert.AreEqual(2u, host.Actor.GunInputSequence);
                host.Send(WorldInputKind.GunShot, 3); Assert.AreEqual(2, host.Handled, "old epoch is refused before execution");
                owner.Player.LoadoutEpoch = 5; owner.Install(host.Record);
                Assert.AreEqual(3u, owner.Inputs.Submit(WorldInputKind.GunShot, new byte[] { 1 }));
                host.Send(WorldInputKind.GunShot, 3, epoch: 5); owner.Confirm(WorldInputKind.GunShot, 3, 5);
                Assert.AreEqual(3u, host.Actor.GunInputSequence); Assert.AreEqual(98, host.Actor.GunAmmo);
                Assert.IsTrue(owner.Satisfied(host.Actor));
            }
        }

        [TestCase(false), TestCase(true)]
        public void FreshProcessResumesAfterSealedCanonicalPrefix_WithOrWithoutOldTransients(bool oldTransient)
        {
            using (var host = new Endpoint(true))
            {
                uint old = oldTransient ? 2u : 90000u;
                host.Send(WorldInputKind.MunitionRelease, old);
                host.Inputs.SealPeer(2); host.Inputs.ResetPeer(2);
                Assert.AreEqual(old, host.Actor.ReleaseInputSequence);
                using (var fresh = new Endpoint(false))
                {
                    if (oldTransient) fresh.Confirm(WorldInputKind.MunitionRelease, old);
                    fresh.Install(host.Record);
                    uint next = fresh.Inputs.Submit(WorldInputKind.MunitionRelease, new byte[] { 1 });
                    Assert.AreEqual(old + 1, next, "same-life reconnect cannot reuse any old authoritative request ID");
                    fresh.Predict(WorldInputKind.MunitionRelease, next);
                    if (oldTransient) fresh.Confirm(WorldInputKind.MunitionRelease, old);
                    Assert.IsTrue(fresh.Predictions(WorldInputKind.MunitionRelease).Contains(next));
                    host.Send(WorldInputKind.MunitionRelease, next);
                    fresh.Confirm(WorldInputKind.MunitionRelease, next); fresh.Install(host.Record);
                    if (oldTransient) fresh.Confirm(WorldInputKind.MunitionRelease, old);
                    Assert.IsTrue(fresh.Satisfied(host.Actor)); Assert.AreEqual(98, host.Actor.Stores[0].Count);
                    Assert.AreEqual(9u, host.Player.LifeId); Assert.AreEqual(4u, host.Player.LoadoutEpoch);
                    host.Send(WorldInputKind.MunitionRelease, old); Assert.AreEqual(2, host.Handled);
                }
            }
        }

        [Test]
        public void PrefixAndSubmissionWrapSkipZero_WhileOlderConfirmationsRemainCovered()
        {
            using (var host = new Endpoint(true)) using (var owner = new Endpoint(false))
            {
                host.Send(WorldInputKind.GunShot, uint.MaxValue - 1); host.Inputs.SealPeer(2);
                owner.Install(host.Record);
                Assert.AreEqual(uint.MaxValue, owner.Inputs.Submit(WorldInputKind.GunShot, new byte[] { 1 }));
                Assert.AreEqual(1u, owner.Inputs.Submit(WorldInputKind.GunShot, new byte[] { 1 }));
                host.Send(WorldInputKind.GunShot, 1); Assert.AreEqual(uint.MaxValue - 1, host.Actor.GunInputSequence);
                host.Send(WorldInputKind.GunShot, uint.MaxValue); Assert.AreEqual(1u, host.Actor.GunInputSequence);
                owner.Confirm(WorldInputKind.GunShot, 1); owner.Confirm(WorldInputKind.GunShot, uint.MaxValue);
                Assert.IsTrue(owner.Satisfied(host.Actor)); Assert.AreEqual(97, host.Actor.GunAmmo);
            }
        }

        [Test]
        public void BoundedWindowSealsOnlyPositionsNoLongerAdmissible()
        {
            using (var host = new Endpoint(true))
            {
                host.Send(WorldInputKind.GunShot, 3000);
                Assert.AreEqual(3000u - WorldInputGate.SequenceWindow, host.Actor.GunInputSequence);
                host.Send(WorldInputKind.GunShot, 951); Assert.AreEqual(1, host.Handled);
                host.Send(WorldInputKind.GunShot, 953); Assert.AreEqual(2, host.Handled);
                Assert.AreEqual(953u, host.Actor.GunInputSequence);
                host.Inputs.SealPeer(2); Assert.AreEqual(3000u, host.Actor.GunInputSequence);
            }
        }

        [Test]
        public void NativeExceptionFinalizesTheDecisionBeforePublishing_AndCannotBeRetried()
        {
            using (var host = new Endpoint(true))
            {
                host.Throw = true;
                Assert.Throws<TargetInvocationException>(() => host.Send(WorldInputKind.GunShot, 1));
                Assert.AreEqual(1u, host.Actor.GunInputSequence); Assert.AreEqual(100, host.Actor.GunAmmo);
                host.Throw = false; host.Send(WorldInputKind.GunShot, 1);
                Assert.AreEqual(1, host.Handled); Assert.AreEqual(100, host.Actor.GunAmmo);
            }
        }

        [Test]
        public void SealingCannotOvertakeAnExecutingHandler_AndNewTrafficDoesNotExtendOldHoles()
        {
            using (var host = new Endpoint(true))
            {
                host.Now = 0; host.Send(WorldInputKind.GunShot, 2);
                host.Inputs.Command += (peer, input) => {
                    if (input.Sequence != 1) return;
                    host.Send(WorldInputKind.GunShot, 1); // reentrant duplicate cannot complete its outer handler
                    host.Inputs.SealPeer(peer);
                    Assert.AreEqual(0u, host.Actor.GunInputSequence, "handler has not returned yet");
                };
                host.Send(WorldInputKind.GunShot, 1);
                Assert.AreEqual(2u, host.Actor.GunInputSequence);
                host.Send(WorldInputKind.GunShot, 4);
                host.Now = .9; host.Send(WorldInputKind.GunShot, 6);
                host.Now = 1.151; host.Inputs.Update();
                Assert.AreEqual(4u, host.Actor.GunInputSequence, "newer gap retains its own full admission window");
                host.Now = 2.051; host.Inputs.Update();
                Assert.AreEqual(6u, host.Actor.GunInputSequence);
            }
        }

        [Test]
        public void FailedPublicationRetriesAfterFiringStops_WithoutReexecutingTheWeapon()
        {
            using (var host = new Endpoint(true))
            {
                var publisher = (Action<ulong, WorldInput>)typeof(WorldInputChannel).GetField("CoverageChanged", Private).GetValue(host.Inputs);
                host.Inputs.CoverageChanged -= publisher;
                int attempts = 0;
                host.Inputs.CoverageChanged += (peer, input) => {
                    if (++attempts == 1) throw new InvalidOperationException("temporary native readback failure");
                    publisher(peer, input);
                };
                Assert.Throws<TargetInvocationException>(() => host.Send(WorldInputKind.GunShot, 1));
                Assert.AreEqual(0u, host.Actor.GunInputSequence);
                host.Inputs.Update(); Assert.AreEqual(1u, host.Actor.GunInputSequence);
                Assert.AreEqual(1, host.Handled); Assert.AreEqual(99, host.Actor.GunAmmo);
                host.Inputs.Update(); Assert.AreEqual(2, attempts, "successful canonical publication clears the retry");
            }
        }

        [Test]
        public void OneFailedTimerPublicationCannotLoseAnotherPeersSealedCoverage()
        {
            using (var host = new Endpoint(true))
            {
                var other = host.Session.AddPlayer(3, "Other");
                other.LifeId = 9; other.LoadoutEpoch = 4; other.IsAlive = true;
                host.Inputs.Command -= (Action<ulong, WorldInput>)typeof(WorldInputChannel).GetField("Command", Private).GetValue(host.Inputs);
                host.Inputs.CoverageChanged -= (Action<ulong, WorldInput>)typeof(WorldInputChannel).GetField("CoverageChanged", Private).GetValue(host.Inputs);
                bool fail = true;
                var published = new HashSet<ulong>();
                host.Inputs.CoverageChanged += (peer, input) => {
                    if (host.Inputs.CompletedSequence(peer, 9, WorldInputKind.GunShot) == 2)
                    {
                        if (peer == 2 && fail) throw new InvalidOperationException("one native publisher fails");
                        published.Add(peer);
                    }
                    host.Inputs.CoveragePublished(peer, input);
                };
                host.Send(WorldInputKind.GunShot, 2);
                Call(host.Inputs, "ProcessInput", 3UL, new WorldInput { Scope = Scope, Life = 9, LoadoutEpoch = 4,
                    Kind = WorldInputKind.GunShot, Sequence = 2, HostTime = 100, Payload = new byte[] { 1 } });
                host.Now = 102;
                Assert.Throws<InvalidOperationException>(() => host.Inputs.Update());
                Assert.IsTrue(published.Contains(3), "all sealed streams reach their publication despite a failing peer");
                fail = false; host.Inputs.Update();
                Assert.IsTrue(published.Contains(2), "failed stream retries without another shot");
            }
        }

        [Test]
        public void ReentrantRearmCannotChangeEpochInsideAnExecutingWeaponHandler()
        {
            using (var host = new Endpoint(true))
            {
                host.Inputs.Command += (peer, input) => {
                    if (input.Kind != WorldInputKind.GunShot || input.Sequence != 1) return;
                    host.Send(WorldInputKind.Rearm, 1);
                    Assert.AreEqual(4u, host.Player.LoadoutEpoch);
                };
                host.Send(WorldInputKind.GunShot, 1);
                Assert.AreEqual(1u, host.Actor.GunInputSequence);
                host.Send(WorldInputKind.Rearm, 1); Assert.AreEqual(4u, host.Player.LoadoutEpoch);
                host.Send(WorldInputKind.Rearm, 2); Assert.AreEqual(5u, host.Player.LoadoutEpoch);
                Assert.AreEqual(1u, host.Actor.GunInputSequence);
                host.Send(WorldInputKind.GunShot, 3, epoch: 5);
                host.Now = 102; host.Inputs.Update();
                Assert.AreEqual(3u, host.Actor.GunInputSequence, "old handler cannot leave an execution marker blocking sealing");
            }
        }

        [Test]
        public void RealJoinBaselineFlushesCoverage_BeforeCommittedReturnAndActorBeforeRosterContinuation()
        {
            using (var host = new Endpoint(true)) using (var fresh = new Endpoint(false))
            using (var motion = new WorldReturningMotionTests.Replica(true, host.Session))
            {
                Set(host.Adapter, "_remotes", motion.Manager);
                var pending = new HashSet<(ulong Peer, uint Life)>();
                Set(host.Adapter, "_pendingAircraftStreams", pending);
                var publisher = (Action<ulong, WorldInput>)typeof(WorldInputChannel).GetField("CoverageChanged", Private).GetValue(host.Inputs);
                host.Inputs.CoverageChanged -= publisher;
                bool fail = true;
                host.Inputs.CoverageChanged += (peer, input) => {
                    if (fail) throw new InvalidOperationException("publication unavailable before capture");
                    publisher(peer, input);
                };
                Assert.Throws<TargetInvocationException>(() => host.Send(WorldInputKind.MunitionRelease, 2));
                host.Player.IsJoiningMission = true;
                host.Adapter.ResetReturningInput(2); Assert.IsEmpty(pending, "not committed yet");
                fail = false;
                var baseline = WorldCodec.ReadInventory(host.Adapter.CaptureJoinBaseline(2));
                Assert.AreEqual(2u, host.Actor.ReleaseInputSequence);
                Assert.AreEqual(host.Record.Version, baseline.Objects[0].Version, "baseline must require the published continuation version");
                fresh.Player.LifeId = 0;
                fresh.Install(host.Record);
                Call(fresh.Adapter, "OnRecord", host.Record);
                Assert.AreEqual(0u, fresh.Inputs.Submit(WorldInputKind.MunitionRelease, new byte[] { 1 }));
                host.Player.IsJoiningMission = false; host.Adapter.ResetReturningInput(2);
                Assert.IsTrue(pending.Contains((2, 9)));
                fresh.Session.ObserveHostLife(2, 9, 4, true, false);
                fresh.Confirm(WorldInputKind.MunitionRelease, 2);
                Assert.IsTrue(fresh.Satisfied(host.Actor), "passive readiness observes covering actor state");
                var sequences = (IDictionary)typeof(WorldInputChannel).GetField("_sequences", Private).GetValue(fresh.Inputs);
                Assert.IsEmpty(sequences, "readiness must not install input sequences");
                var views = (IDictionary)typeof(NativeWorldReplication).GetField("_views", Private).GetValue(fresh.Adapter);
                Assert.IsFalse((bool)Call(fresh.Adapter, "ApplyAircraft", views[host.ActorId]),
                    "active application seeds continuation but cannot verify an absent native body");
                Assert.AreEqual(3u, fresh.Inputs.Submit(WorldInputKind.MunitionRelease, new byte[] { 1 }));
            }
        }
    }
}
