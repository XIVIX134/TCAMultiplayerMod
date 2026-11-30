using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class WorldMotionClockTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);

        private static AircraftStatePacket Pose(float simulationTime, double x, uint sequence = 0) => new AircraftStatePacket {
            PlayerId = 2, AircraftType = "Su-25 VVS", SequenceNumber = sequence, Timestamp = simulationTime,
            PosX = x, PosY = 500, RotW = 1, VelX = 120 };

        private static WorldRecord Canonical(uint version, double hostTime, AircraftStatePacket motion) => new WorldRecord(
            Scope, 1, version, WorldObjectKind.Aircraft, 2, 9, "Su-25 VVS", new WorldActorState {
                Motion = motion, Alive = true, LoadoutEpoch = 4, GunAmmo = 37, Flares = 11, Chaff = 6 }.Serialize(), hostTime);

        private static void Deliver(WorldReturningMotionTests.Replica replica, WorldRecord record, float localTime)
            => replica.Manager.HandleWorldStatePacket(record, WorldActorState.Deserialize(record.Payload).Motion, localTime);

        [TestCase(.825f), TestCase(1f), TestCase(1.2f)]
        public void OwnerSimulationClockAndNativeVelocityStayInSameUnits_ThroughExtrapolation(float ownerRate)
        {
            using (var replica = new WorldReturningMotionTests.Replica(false))
            {
                WorldRecord previous = null;
                for (int frame = 0; frame <= 200; frame++) {
                    float localTime = frame * .02f;
                    float simulationTime = 100 + localTime * ownerRate;
                    var motion = Pose(simulationTime, 1000 + 120 * (simulationTime - 100), (uint)frame);
                    Assert.IsTrue(NativeWorldReplication.TryPrepareAircraftMotion(previous, 9, false, ref motion));
                    previous = Canonical((uint)frame + 1, 10000 + localTime, motion);
                    Deliver(replica, previous, localTime);
                    replica.Peer.Buffer.GetInterpolatedState(localTime);
                }
                Assert.IsTrue(replica.Peer.Buffer.TryGetSampleStats(out int count, out float remoteSpan, out float localSpan));
                Assert.AreEqual(ownerRate, remoteSpan / localSpan, .002,
                    "record capture wall time must not replace physics simulation time");
                var newest = WorldActorState.Deserialize(previous.Payload).Motion;
                Assert.AreEqual(120, newest.VelX);
                Assert.AreEqual(1u, newest.SequenceNumber, "owner packet counters are not canonical stream identities");

                // Stop delivery long enough to exercise real bounded extrapolation.
                InterpolationSample rendered = default;
                for (int step = 1; step <= 25; step++) rendered = replica.Peer.Buffer.GetInterpolatedState(4 + step * .02f);
                Assert.Greater(replica.Peer.Buffer.LastExtrapolationSeconds, 0);
                double extrapolatedSimulationSeconds = Math.Max(0, Math.Min(.1,
                    replica.Peer.Buffer.LastRenderTime - newest.Timestamp));
                Assert.AreEqual(newest.PosX + newest.VelX * extrapolatedSimulationSeconds, rendered.PosX, .002);
                Assert.AreEqual(newest.Timestamp, rendered.RemoteTimestamp);
            }
        }

        [TestCase(false), TestCase(true)]
        public void ScopedReturnResetsClockAndLearnedRate_OnHostAndObserver_EvenWhenOwnerClockContinues(bool restartClock)
        {
            using (var host = new WorldReturningMotionTests.Replica(true))
            using (var observer = new WorldReturningMotionTests.Replica(false))
            {
                WorldRecord previous = null;
                for (int frame = 0; frame < 180; frame++) {
                    float localTime = frame * .02f;
                    float simulationTime = 100 + localTime * 1.2f;
                    var motion = Pose(simulationTime, 1000 + 120 * (simulationTime - 100), (uint)frame);
                    Assert.IsTrue(NativeWorldReplication.TryPrepareAircraftMotion(previous, 9, false, ref motion));
                    previous = Canonical((uint)frame + 1, 5000 + localTime, motion);
                    Deliver(host, previous, localTime); Deliver(observer, previous, localTime);
                    host.Peer.Buffer.GetInterpolatedState(localTime); observer.Peer.Buffer.GetInterpolatedState(localTime);
                }
                var old = previous;
                host.Manager.ResetReturningMotion(2, 9);
                float ownerTime = restartClock ? 2 : WorldActorState.Deserialize(old.Payload).Motion.Timestamp + 5;
                var fresh = Pose(ownerTime, 2000);
                Assert.IsTrue(NativeWorldReplication.TryPrepareAircraftMotion(old, 9, true, ref fresh));
                Assert.AreEqual(2u, fresh.SequenceNumber);
                var returned = Canonical(181, 5010, fresh);
                Deliver(host, returned, 10); Deliver(observer, returned, 10);
                foreach (var replica in new[] { host, observer }) {
                    Assert.AreEqual(1, replica.Peer.Buffer.Count);
                    var adopted = replica.Peer.Buffer.GetInterpolatedState(10);
                    Assert.AreEqual(2000, adopted.PosX, .002);
                    Assert.AreEqual(ownerTime, adopted.RemoteTimestamp);
                    Assert.AreEqual(1, replica.Peer.Buffer.LastRenderClockRate, .0001, "old sender rate must not survive a stream change");
                }
                previous = returned;
                for (int frame = 1; frame <= 100; frame++) {
                    float simulationTime = ownerTime + frame * .02f * .825f;
                    var motion = Pose(simulationTime, 2000 + 120 * (simulationTime - ownerTime), (uint)frame);
                    Assert.IsTrue(NativeWorldReplication.TryPrepareAircraftMotion(previous, 9, false, ref motion));
                    previous = Canonical((uint)frame + 181, 5010 + frame * .02, motion);
                    Deliver(host, previous, 10 + frame * .02f); Deliver(observer, previous, 10 + frame * .02f);
                    host.Peer.Buffer.GetInterpolatedState(10 + frame * .02f);
                    observer.Peer.Buffer.GetInterpolatedState(10 + frame * .02f);
                }
                foreach (var replica in new[] { host, observer }) {
                    Assert.IsTrue(replica.Peer.Buffer.TryGetSampleStats(out int count, out float remoteSpan, out float localSpan));
                    Assert.AreEqual(.825, remoteSpan / localSpan, .002);
                    Deliver(replica, old, 12.1f);
                    Assert.AreEqual(2u, replica.Peer.MotionStream, "stale world versions cannot restore the retired stream");
                    Assert.AreEqual(281u, replica.Peer.LastSequenceNumber);
                }
            }
        }

        [Test]
        public void PoseTravelIsBoundedFromLastAcceptedPose_NotFromLaterActorRepublication()
        {
            // 0.7 s pose gap at 300 m/s while host-fired shots kept republishing the actor.
            var previous = Pose(50, 0);
            var next = Pose(50.7f, 210);
            Assert.IsTrue(NativeWorldReplication.PoseTravelAllowed(.7, previous, next),
                "the travel window must cover the whole gap since the previous accepted pose");
            Assert.IsFalse(NativeWorldReplication.PoseTravelAllowed(.01, previous, next),
                "a 0.01 s window (the latest shot republication) wrongly freezes a moving aircraft");
            Assert.IsFalse(NativeWorldReplication.PoseTravelAllowed(.7, previous, Pose(50.7f, 5000)),
                "a genuine teleport remains rejected");
        }

        [TestCase(49f), TestCase(50f)]
        public void HigherWorldVersionCannotHideAnOlderOrDuplicateOwnerPose_WithoutVerifiedStreamChange(float staleTime)
        {
            var oldMotion = Pose(50, 100); oldMotion.SequenceNumber = 4;
            var old = Canonical(80, 500, oldMotion);
            var stale = Pose(staleTime, 50, 999);
            Assert.IsFalse(NativeWorldReplication.TryPrepareAircraftMotion(old, 9, false, ref stale));
            Assert.IsTrue(NativeWorldReplication.TryPrepareAircraftMotion(old, 9, true, ref stale));
            Assert.AreEqual(5u, stale.SequenceNumber, "only the verified pending stream transition authorizes a clock reset");
            Assert.AreEqual(staleTime, stale.Timestamp);
        }

        [Test]
        public void ReorderedOuterPoseIsRejectedByGate_AndNewerOuterSequenceWithStaleInnerClockCannotPublish()
        {
            using (var replica = new WorldReturningMotionTests.Replica(true))
            using (var connection = new ConnectionManager(new FakeNetworkHarness().CreateHost()))
            using (var input = new WorldInputChannel(replica.Session, connection, Scope, () => 500))
            using (var states = new WorldSyncChannel(replica.Session, connection, Scope, () => 500))
            {
                var player = replica.Session.GetPlayer(2); player.SelectedAircraft = "Su-25 VVS";
                var motion = Pose(50, 100); motion.SequenceNumber = 1;
                var record = states.World.Create(WorldObjectKind.Aircraft, 2, 9, "Su-25 VVS", new WorldActorState {
                    Motion = motion, Alive = true, LoadoutEpoch = 4 }.Serialize());
                var adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                Action<string, object> set = (name, value) => typeof(NativeWorldReplication)
                    .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(adapter, value);
                set("_session", replica.Session); set("_states", states); set("_inputs", input);
                set("_playerObjects", new Dictionary<ulong, ulong> { [2] = record.Id });
                set("_pendingAircraftStreams", new HashSet<(ulong, uint)>());
                var accept = typeof(NativeWorldReplication).GetMethod("AcceptAircraft", BindingFlags.Instance | BindingFlags.NonPublic);
                int commands = 0;
                input.Command += (peer, command) => { commands++; accept.Invoke(adapter, new object[] { peer, command }); };
                Func<uint, float, byte[]> frame = (sequence, time) => WorldCodec.Input(new WorldInput {
                    Scope = Scope, Life = 9, LoadoutEpoch = 4, Sequence = sequence,
                    Kind = WorldInputKind.AircraftPose, HostTime = 500,
                    Payload = AmmoBeltAircraftRequest.Serialize(Pose(time, 50, sequence), "") });
                connection.Router.Route(2, frame(900, 49)); // valid envelope, stale inner pose
                connection.Router.Route(2, frame(899, 99)); // reordered envelope, future-looking inner pose
                connection.Router.Route(2, frame(901, 50)); // newer envelope, duplicate physics tick
                Assert.AreEqual(2, commands, "the shared gate must discard reordered outer sequences before the adapter");
                Assert.AreEqual(1u, states.World.Objects[record.Id].Version,
                    "AcceptAircraft must reject stale inner clocks before native restoration or canonical publication");
                Assert.AreEqual(50, WorldActorState.Deserialize(states.World.Objects[record.Id].Payload).Motion.Timestamp);
                Assert.AreEqual(0, replica.Peer.Buffer.Count);
            }
        }

        [Test]
        public void NonPoseActorUpdatesAdvanceVersionWithoutClockSamplesOrConsumingReturnReset()
        {
            using (var replica = new WorldReturningMotionTests.Replica(true))
            {
                var motion = Pose(50, 100); motion.SequenceNumber = 1;
                Deliver(replica, Canonical(80, 500, motion), 1);
                replica.Manager.ResetReturningMotion(2, 9);
                Deliver(replica, Canonical(81, 510, motion), 2); // actor stores changed, physics tick did not
                Assert.AreEqual(81u, replica.Peer.LastSequenceNumber);
                Assert.AreEqual(1, replica.Peer.Buffer.Count);
                Assert.AreEqual(0, replica.Peer.Buffer.DroppedOutOfOrderSamples);
                Assert.IsTrue(replica.Peer.ResetMotionPending);
                var returned = Pose(2, 175); returned.SequenceNumber = 2;
                Deliver(replica, Canonical(82, 511, returned), 3);
                Assert.AreEqual(1, replica.Peer.Buffer.Count);
                Assert.IsFalse(replica.Peer.ResetMotionPending);
                Assert.AreEqual(175, replica.Peer.Buffer.GetInterpolatedState(3).PosX);
                Deliver(replica, Canonical(81, 510, motion), 4);
                Assert.AreEqual(2u, replica.Peer.MotionStream);
                Assert.AreEqual(82u, replica.Peer.LastSequenceNumber);
            }
        }

        [Test]
        public void StreamMarkerWrapRemainsDistinct_WithoutChangingLifeOrClockUnits()
        {
            var motion = Pose(50, 100); motion.SequenceNumber = uint.MaxValue;
            var old = Canonical(80, 500, motion);
            var fresh = Pose(2, 100);
            Assert.IsTrue(NativeWorldReplication.TryPrepareAircraftMotion(old, 9, true, ref fresh));
            Assert.AreEqual(1u, fresh.SequenceNumber);
            Assert.AreEqual(2, fresh.Timestamp); Assert.AreEqual(120, fresh.VelX);
        }
    }
}
