using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class WorldReturningMotionTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);

        internal sealed class Replica : IDisposable
        {
            internal readonly GameSession Session;
            internal readonly FloatingOriginService Origin = new FloatingOriginService();
            internal readonly AircraftSpawner Spawner;
            internal readonly RemoteAircraftManager Manager;
            internal readonly RemotePeerState Peer;
            private readonly bool _ownsSession;

            internal Replica(bool host, GameSession session = null)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("ReturningMotion"));
                _ownsSession = session == null;
                Session = session ?? new GameSession(host) { SessionId = Scope.Session, MatchId = Scope.Match, LocalPeerId = host ? 1UL : 3UL };
                if (session == null)
                {
                    var player = Session.AddPlayer(2, "Returning pilot");
                    player.LifeId = 9; player.IsAlive = true; player.LoadoutEpoch = 4;
                    player.AwaitingFirstAircraft = false; player.ParticipatedMatch = Scope.Match;
                    foreach (var phase in new[] { host ? GameState.HostingLobby : GameState.ClientLobby,
                        GameState.Loading, GameState.Spawning, GameState.InGame })
                        Assert.IsTrue(Session.StateMachine.TryTransition(phase));
                }
                Spawner = new AircraftSpawner(Origin);
                Manager = new RemoteAircraftManager(Session, Spawner, Origin);
                Peer = new RemotePeerState { PeerId = 2, LifeId = Session.GetPlayer(2).LifeId,
                    Buffer = new InterpolationBuffer(interpolationDelay: 0), IsSpawned = true };
                // A managed receiver with an existing aircraft avoids invoking Unity's
                // spawner. The production receive/ordering/interpolation path still runs.
                var peers = (Dictionary<ulong, RemotePeerState>)typeof(RemoteAircraftManager)
                    .GetField("_peers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Manager);
                peers.Add(2, Peer);
            }

            public void Dispose()
            {
                Manager.Dispose(); Spawner.Dispose(); Origin.Dispose();
                if (_ownsSession) Session.Dispose();
            }
        }

        private static AircraftStatePacket Pose(uint sequence, float clock, double x) => new AircraftStatePacket
        { PlayerId = 2, SequenceNumber = sequence, Timestamp = clock, PosX = x, PosY = 500, RotW = 1 };

        private static WorldRecord Record(uint version, double hostTime, AircraftStatePacket motion,
            WorldScope? scope = null, uint life = 9, uint stream = 1)
        {
            motion.SequenceNumber = stream;
            return new WorldRecord(scope ?? Scope, 1, version, WorldObjectKind.Aircraft, 2, life, "Su-25 VVS",
                new WorldActorState { Motion = motion, Alive = true, LoadoutEpoch = 4, Loadout = "Used stores",
                    GunAmmo = 37, Flares = 11, Chaff = 6 }.Serialize(), hostTime);
        }

        private static void Deliver(Replica replica, WorldRecord record, float receiveTime)
            => replica.Manager.HandleWorldStatePacket(record, WorldActorState.Deserialize(record.Payload).Motion, receiveTime);

        [TestCase(true), TestCase(false)]
        public void RestartedOwnerLowerSequenceAndClock_StillMovesHostAndObserver(bool host)
        {
            using (var replica = new Replica(host))
            {
                var before = Pose(900000, 7200, 100);
                var previous = Record(15000, 8000, before);
                Deliver(replica, previous, 100);
                Assert.AreEqual(100, replica.Peer.Buffer.GetInterpolatedState(100).PosX);

                if (host) replica.Manager.ResetReturningMotion(2, 9);
                Assert.AreEqual(1, replica.Peer.Buffer.Count, "admission cannot leave an empty buffer teleporting the retained aircraft");
                var fresh = Pose(0, 2, 175);
                var next = Record(15001, 8010, fresh, stream: 2);
                Deliver(replica, next, 110);
                var adopted = replica.Peer.Buffer.GetInterpolatedState(111);
                Assert.AreEqual(175, adopted.PosX, .001, "accepted input must actually become the receiver's pose");
                Assert.AreEqual(2, adopted.RemoteTimestamp, .001, "the admitted stream keeps the owner simulation clock and native velocity units");
                Assert.AreEqual(15001u, replica.Peer.LastSequenceNumber);
                Assert.AreEqual(0, replica.Peer.Buffer.DroppedOutOfOrderSamples);

                // These are delayed canonical frames from the old connection's era,
                // including a source sequence/clock far larger than the new process.
                Deliver(replica, previous, 112);
                Deliver(replica, next, 112);
                Assert.AreEqual(175, replica.Peer.Buffer.GetInterpolatedState(112).PosX, .001);
                Assert.AreEqual(15001u, replica.Peer.LastSequenceNumber);
                var stillCanonical = WorldActorState.Deserialize(next.Payload);
                Assert.AreEqual(37, stillCanonical.GunAmmo); Assert.AreEqual(11, stillCanonical.Flares);
                Assert.AreEqual(9u, replica.Session.GetPlayer(2).LifeId);
                Assert.AreEqual(4u, replica.Session.GetPlayer(2).LoadoutEpoch);
            }
        }

        [Test]
        public void AdmissionResetRetainsOrderingUntilFirstNewPose_AndDoesNotAffectAnotherLife()
        {
            using (var replica = new Replica(true))
            {
                var before = Pose(100000, 5000, 80);
                Deliver(replica, Record(500, 6000, before), 100);
                replica.Manager.ResetReturningMotion(2, 8);
                Assert.IsFalse(replica.Peer.ResetMotionPending);
                replica.Manager.ResetReturningMotion(2, 9);
                Assert.IsTrue(replica.Peer.ResetMotionPending);
                Deliver(replica, Record(499, 5999, before), 101);
                Assert.IsTrue(replica.Peer.ResetMotionPending, "a stale frame cannot consume the reset");
                Assert.AreEqual(80, replica.Peer.Buffer.GetInterpolatedState(101).PosX);

                var fresh = Pose(1, 1, 140);
                Deliver(replica, Record(501, 6010, fresh, stream: 2), 110);
                Assert.IsFalse(replica.Peer.ResetMotionPending);
                Assert.AreEqual(1, replica.Peer.Buffer.Count);
                Assert.AreEqual(140, replica.Peer.Buffer.GetInterpolatedState(110).PosX);
            }
        }

        [Test]
        public void CanonicalMotionRejectsPreviousMatchLifeAndOwner_WithoutConsumingItsVersion()
        {
            using (var replica = new Replica(true))
            {
                var pose = Pose(2, 1, 300);
                replica.Manager.HandleWorldStatePacket(Record(900, 50, pose, new WorldScope(42, 6)), pose, 100);
                replica.Manager.HandleWorldStatePacket(Record(900, 50, pose, life: 8), pose, 100);
                var forged = pose; forged.PlayerId = 3;
                replica.Manager.HandleWorldStatePacket(Record(900, 50, pose), forged, 100);
                Assert.AreEqual(0, replica.Peer.Buffer.Count);
                Assert.IsFalse(replica.Peer.HasReceivedSequence);
                Deliver(replica, Record(2, 51, pose), 101);
                Assert.AreEqual(300, replica.Peer.Buffer.GetInterpolatedState(101).PosX);
            }
        }

        [Test]
        public void CanonicalVersionWrapKeepsOrdering_WhenOwnerSequenceRestarts()
        {
            using (var replica = new Replica(false))
            {
                var before = Pose(90000, 9000, 100);
                Deliver(replica, Record(uint.MaxValue, 100, before), 50);
                var fresh = Pose(0, 1, 120);
                Deliver(replica, Record(1, 101, fresh, stream: 2), 51);
                Assert.AreEqual(1u, replica.Peer.LastSequenceNumber);
                Deliver(replica, Record(uint.MaxValue, 100, before), 52);
                Assert.AreEqual(120, replica.Peer.Buffer.GetInterpolatedState(52).PosX, .001);
            }
        }
    }
}
