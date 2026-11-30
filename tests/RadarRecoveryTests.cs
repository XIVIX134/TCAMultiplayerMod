using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class RadarRecoveryTests
    {
        internal sealed class Peer : IDisposable
        {
            internal readonly GameSession Session;
            internal readonly ConnectionManager Connection;
            internal readonly FloatingOriginService Origin = new FloatingOriginService();
            internal readonly AircraftSpawner Spawner;
            internal readonly RemoteAircraftManager Remotes;
            internal readonly RadarSyncSystem Radar;
            internal uint? Stream = 7;

            internal Peer(bool host = true)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("RadarRecovery"));
                var network = new FakeNetworkHarness();
                Connection = new ConnectionManager(host ? network.CreateHost(1) : network.CreateClient(2));
                Session = new GameSession(host) { SessionId = 42, MatchId = 7, LocalPeerId = host ? 1UL : 2UL };
                for (ulong id = 1; id <= 3; id++)
                {
                    var player = Session.AddPlayer(id, "Pilot " + id);
                    player.LifeId = id == 2 ? 9u : 4u;
                    player.LoadoutEpoch = 4; player.IsAlive = true; player.ParticipatedMatch = 7;
                }
                Spawner = new AircraftSpawner(Origin);
                Remotes = new RemoteAircraftManager(Session, Spawner, Origin);
                Radar = new RadarSyncSystem(Session, Connection, new PacketRouter(), Remotes);
                Radar.UseWorldAuthority(_ => Stream);
            }

            public void Dispose()
            {
                Radar.Dispose(); Remotes.Dispose(); Spawner.Dispose(); Origin.Dispose();
                Connection.Dispose(); Session.Dispose();
            }
        }

        internal static RadarLockPacket Lock(uint sequence, uint stream = 7, bool locked = true)
            => new RadarLockPacket { SessionId = 42, MatchId = 7, LifeId = 9, TargetLifeId = locked ? 4u : 0u,
                LockerId = 2, TargetId = locked ? 3UL : 0UL, Sequence = sequence,
                AircraftStream = stream, RadarActive = true, IsLocked = locked };

        private static bool Current(RadarSyncSystem radar, RadarLockPacket packet)
            => (bool)typeof(RadarSyncSystem).GetMethod("IsCurrentLock", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(radar, new object[] { packet });

        private static bool NeedsPublication(RadarSyncSystem radar)
            => (bool)typeof(RadarSyncSystem).GetMethod("NeedsStreamPublication", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(radar, null);

        [Test]
        public void SameLifeLowSequenceRequiresNewCanonicalStream_OldHighPacketsCannotReviveLock()
        {
            using (var peer = new Peer())
            {
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, Lock(900000)));
                peer.Radar.CleanupPeerRadar(2);
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(2, Lock(1)), "disconnect is not a stream grant");
                peer.Stream = null; // Verified entry is waiting for its first published pose.
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(2, Lock(900001)));
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(2, Lock(1, 8)));
                peer.Stream = 8;
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, Lock(1, 8)));
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(2, Lock(900002)), "old reliable lock after rejoin");
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(2, Lock(900003, locked: false)), "old unlock cannot clear a fresh lock");
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, Lock(2, 8, locked: false)));
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(2, Lock(1, 8)), "reordered fresh lock after unlock");
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(2, Lock(2, 8, locked: false)), "duplicate unlock");
                Assert.AreEqual(9u, peer.Session.GetPlayer(2).LifeId);
                Assert.AreEqual(4u, peer.Session.GetPlayer(2).LoadoutEpoch);
            }
        }

        [TestCase("session"), TestCase("match"), TestCase("owner-life"), TestCase("target-life")]
        [TestCase("sequence"), TestCase("sender"), TestCase("disconnected"), TestCase("joining")]
        [TestCase("dead"), TestCase("respawning"), TestCase("stream"), TestCase("pending")]
        public void InvalidRequestsCannotConsumeCurrentSequenceBarrier(string invalid)
        {
            using (var peer = new Peer())
            {
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, Lock(100)));
                var packet = Lock(10000);
                var owner = peer.Session.GetPlayer(2);
                ulong sender = 2;
                switch (invalid)
                {
                    case "session": packet.SessionId++; break;
                    case "match": packet.MatchId++; break;
                    case "owner-life": packet.LifeId--; break;
                    case "target-life": packet.TargetLifeId--; break;
                    case "sequence": packet.Sequence = 0; break;
                    case "sender": sender = 3; break;
                    case "disconnected": owner.IsConnected = false; break;
                    case "joining": owner.IsJoiningMission = true; break;
                    case "dead": owner.IsAlive = false; break;
                    case "respawning": owner.IsAwaitingRespawn = true; break;
                    case "stream": packet.AircraftStream--; break;
                    case "pending": peer.Stream = null; break;
                }
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(sender, packet));
                owner.IsConnected = true; owner.IsJoiningMission = false;
                owner.IsAlive = true; owner.IsAwaitingRespawn = false; peer.Stream = 7;
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, Lock(101)), "invalid high sequence must not poison valid work");
            }
        }

        [Test]
        public void QueuedNativeLockIsInvalidatedByReturnAndTargetDeath()
        {
            using (var peer = new Peer())
            {
                var queued = Lock(100);
                Assert.IsTrue(Current(peer.Radar, queued));
                peer.Stream = null;
                Assert.IsFalse(Current(peer.Radar, queued), "pending native creation cannot cross a returning entry");
                peer.Stream = 8;
                Assert.IsFalse(Current(peer.Radar, queued), "the native retry must reject old streams too");
                queued.AircraftStream = 8;
                Assert.IsTrue(Current(peer.Radar, queued));
                peer.Session.GetPlayer(3).LifeId++;
                Assert.IsFalse(Current(peer.Radar, queued), "target-life validation still gates delayed native creation");
            }
        }

        [Test]
        public void SenderRepublishesUnchangedLockAfterMarkerArrives_WithoutInventingLife()
        {
            using (var peer = new Peer(host: false))
            {
                Assert.IsTrue(NeedsPublication(peer.Radar));
                Assert.IsTrue(peer.Radar.TryCreateRadarLockPacket(3, true, true, out var old));
                Assert.AreEqual(1u, old.Sequence); Assert.AreEqual(7u, old.AircraftStream);
                Assert.IsFalse(NeedsPublication(peer.Radar));
                typeof(RadarSyncSystem).GetField("_lockSequence", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(peer.Radar, 900000u);
                peer.Stream = null;
                Assert.IsFalse(peer.Radar.TryCreateRadarLockPacket(3, true, true, out _));
                peer.Stream = 8;
                Assert.IsTrue(NeedsPublication(peer.Radar), "a stable target must still be republished under the host marker");
                peer.Session.RestoreAircraftOnJoin = true;
                Assert.IsFalse(peer.Radar.TryCreateRadarLockPacket(3, true, true, out _));
                peer.Session.RestoreAircraftOnJoin = false;
                Assert.IsTrue(NeedsPublication(peer.Radar));
                Assert.IsTrue(peer.Radar.TryCreateRadarLockPacket(3, true, true, out var fresh));
                Assert.AreEqual(1u, fresh.Sequence); Assert.AreEqual(8u, fresh.AircraftStream);
                Assert.AreEqual(old.LifeId, fresh.LifeId); Assert.AreEqual(old.TargetLifeId, fresh.TargetLifeId);
                Assert.IsFalse(NeedsPublication(peer.Radar));
            }
        }

        [Test]
        public void HostIssuedStreamCanWrapToZero_WithoutAdmittingPreviousStream()
        {
            using (var peer = new Peer())
            {
                peer.Stream = uint.MaxValue;
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, Lock(900000, uint.MaxValue)));
                peer.Stream = 0;
                Assert.IsTrue(peer.Radar.TryAcceptRadarLock(2, Lock(1, 0)));
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(2, Lock(900001, uint.MaxValue)));
            }
        }

        [Test]
        public void ObserverNeverAdoptsRawOwnerOrRelayedRequests()
        {
            using (var peer = new Peer(host: false))
            {
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(2, Lock(10000)));
                Assert.IsFalse(peer.Radar.TryAcceptRadarLock(1, Lock(10001)));
                var barriers = (System.Collections.IDictionary)typeof(RadarSyncSystem)
                    .GetField("_lockVersions", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(peer.Radar);
                Assert.AreEqual(0, barriers.Count, "observer radar remains driven by canonical RadarState");
            }
        }

        [Test]
        public void RadarWireRequiresAircraftStreamIncludingWrappedZero()
        {
            var original = Lock(1, 0);
            var bytes = PacketSerializer.SerializeRadarLock(original);
            Assert.AreEqual(47, bytes.Length);
            var decoded = PacketSerializer.DeserializeRadarLock(bytes);
            Assert.AreEqual(original.SessionId, decoded.SessionId); Assert.AreEqual(1u, decoded.Sequence);
            Assert.AreEqual(0u, decoded.AircraftStream); Assert.IsTrue(decoded.IsLocked);
            var legacy = new byte[43]; Array.Copy(bytes, legacy, legacy.Length);
            Assert.AreEqual(0u, PacketSerializer.DeserializeRadarLock(legacy).Sequence,
                "a missing stream is invalid, rather than silently being treated as stream zero");
        }

        [Test]
        public void CanonicalProviderValidatesActualActorAndEntryState_AndFindsClientActorWithoutHostIndex()
        {
            using (var peer = new Peer())
            using (var states = new WorldSyncChannel(peer.Session, peer.Connection, new WorldScope(42, 7)))
            {
                var pending = new HashSet<(ulong Peer, uint Life)>();
                var adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                Action<string, object> field = (name, value) => typeof(NativeWorldReplication)
                    .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(adapter, value);
                field("_session", peer.Session); field("_states", states);
                field("_playerObjects", new Dictionary<ulong, ulong>()); field("_pendingAircraftStreams", pending);
                Assert.IsNull(adapter.GetAircraftInputStream(2));
                var state = new WorldActorState { Motion = new AircraftStatePacket { PlayerId = 2, SequenceNumber = 0, RotW = 1 },
                    Alive = true, LoadoutEpoch = 4 };
                var actor = states.World.Create(WorldObjectKind.Aircraft, 2, 9, "Su-25 VVS", state.Serialize());
                Assert.AreEqual(0u, adapter.GetAircraftInputStream(2), "wrapped stream zero is available through the client lookup too");
                pending.Add((2, 9)); Assert.IsNull(adapter.GetAircraftInputStream(2)); pending.Clear();
                var owner = peer.Session.GetPlayer(2);
                owner.IsJoiningMission = true; Assert.IsNull(adapter.GetAircraftInputStream(2)); owner.IsJoiningMission = false;
                owner.IsConnected = false; Assert.IsNull(adapter.GetAircraftInputStream(2)); owner.IsConnected = true;
                owner.IsAlive = false; Assert.IsNull(adapter.GetAircraftInputStream(2)); owner.IsAlive = true;
                owner.IsAwaitingRespawn = true; Assert.IsNull(adapter.GetAircraftInputStream(2)); owner.IsAwaitingRespawn = false;
                owner.LifeId++; Assert.IsNull(adapter.GetAircraftInputStream(2)); owner.LifeId--;
                peer.Session.MatchId++; Assert.IsNull(adapter.GetAircraftInputStream(2)); peer.Session.MatchId--;
                state.Alive = false; states.World.Update(actor.Id, state.Serialize());
                Assert.IsNull(adapter.GetAircraftInputStream(2), "a dead canonical actor cannot issue radar commands");
                state.Alive = true; states.World.Update(actor.Id, state.Serialize());
                Assert.AreEqual(0u, adapter.GetAircraftInputStream(2));
            }
        }
    }
}
