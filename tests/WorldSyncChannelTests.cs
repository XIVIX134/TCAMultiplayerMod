using System;
using System.Linq;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [NonParallelizable]
    public class WorldSyncChannelTests
    {
        private static readonly WorldScope Scope = new WorldScope(7, 8);

        private sealed class Scenario : IDisposable
        {
            internal readonly FakeNetworkHarness Network;
            internal readonly ConnectionManager[] Connections;
            internal readonly WorldSyncChannel[] Channels;
            internal Scenario(PacketChaosSettings chaos = null)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("WorldChannelTests"));
                Network = new FakeNetworkHarness(chaos);
                Connections = new[] { new ConnectionManager(Network.CreateHost(1)),
                    new ConnectionManager(Network.CreateClient(2)), new ConnectionManager(Network.CreateClient(3)) };
                Connections[0].HostSession("World", 7999);
                Connections[1].JoinSession("fake", 7999); Connections[2].JoinSession("fake", 7999);
                Pump(5);
                Connections[1].TryCompleteLobbyWelcome(1, 2, Connections[0].Session.SessionId);
                Connections[2].TryCompleteLobbyWelcome(1, 3, Connections[0].Session.SessionId);
                Channels = Connections.Select(c => new WorldSyncChannel(c.Session, c, Scope)).ToArray();
            }
            internal void Pump(int frames)
            {
                for (int i = 0; i < frames; i++)
                {
                    Network.AdvanceFrame(.02);
                    foreach (var c in Connections) c.Update(.02f);
                    if (Channels != null) foreach (var channel in Channels) channel.Update(.02f);
                }
            }
            public void Dispose()
            {
                foreach (var c in Channels) c.Dispose();
                foreach (var c in Connections) c.Dispose();
            }
        }

        [Test]
        public void MissedMovementUpdate_InventoryRepairsBothClientsThroughActualTransport()
        {
            bool drop = false;
            using (var s = new Scenario(new PacketChaosSettings
            {
                DecidePacket = p => new PacketChaosDecision { Drop = drop && p.SourcePeerId == 1 }
            }))
            {
                var record = s.Channels[0].World.Create(WorldObjectKind.Vehicle, 1, 0, "T72", new byte[] { 1 });
                s.Pump(15);
                drop = true;
                s.Channels[0].World.Update(record.Id, new byte[] { 7 });
                s.Pump(25);
                Assert.AreEqual(1, s.Channels[1].World.Objects[record.Id].Payload[0]);
                drop = false;
                s.Pump(160);
                foreach (var client in s.Channels.Skip(1))
                {
                    Assert.AreEqual(7, client.World.Objects[record.Id].Payload[0]);
                    Assert.That(client.RepairRecordsRequested, Is.GreaterThan(0));
                }
            }
        }

        [Test]
        public void AClientMissingTheEntireSpawn_CatchesUpFromInventory()
        {
            using (var s = new Scenario())
            {
                var record = s.Channels[0].World.Create(WorldObjectKind.Munition, 2, 1, "V750", new byte[] { 1 });
                s.Channels[0].World.Update(record.Id, new byte[] { 5 });
                s.Pump(20);
                // Recreate the client's replication layer: it has no launch history at all.
                s.Channels[2].Dispose();
                s.Channels[2] = new WorldSyncChannel(s.Connections[2].Session, s.Connections[2], Scope);
                s.Pump(150);
                Assert.AreEqual(5, s.Channels[2].World.Objects[record.Id].Payload[0]);
                Assert.That(s.Channels[2].RepairRecordsRequested, Is.GreaterThan(0));
            }
        }

        [Test]
        public void LossDuplicationAndReordering_ConvergeWithoutResurrectingRetiredObjects()
        {
            using (var s = new Scenario(new PacketChaosSettings
            {
                Seed = 998, LossRate = .12, DuplicateRate = .15,
                MinimumLatencySeconds = .01, MaximumLatencySeconds = .08, ReorderWindowSeconds = .1
            }))
            {
                var dead = s.Channels[0].World.Create(WorldObjectKind.Countermeasure, 2, 1, "Flare", new byte[] { 1 });
                var live = s.Channels[0].World.Create(WorldObjectKind.Damage, 2, 1, "Airframe", new byte[] { 100 });
                s.Pump(50);
                s.Channels[0].World.Remove(Scope, dead.Id);
                s.Channels[0].World.Update(live.Id, new byte[] { 18 });
                s.Pump(300);
                foreach (var c in s.Channels.Skip(1))
                {
                    Assert.IsFalse(c.World.Objects.ContainsKey(dead.Id));
                    Assert.AreEqual(18, c.World.Objects[live.Id].Payload[0]);
                    Assert.IsFalse(c.World.Accept(dead));
                }
            }
        }

        [Test]
        public void MatchReset_DoesNotPublishOldDeathsUnderTheNewMatch()
        {
            using (var s = new Scenario())
            {
                s.Channels[0].World.Create(WorldObjectKind.Vehicle, 1, 0, "T72", new byte[] { 1 });
                s.Pump(10);
                var next = new WorldScope(Scope.Session, Scope.Match + 1);
                foreach (var c in s.Channels) c.Reset(next);
                var current = s.Channels[0].World.Create(WorldObjectKind.Vehicle, 1, 0, "T72", new byte[] { 2 });
                s.Pump(150);
                foreach (var c in s.Channels.Skip(1)) Assert.AreEqual(2, c.World.Objects[current.Id].Payload[0]);
            }
        }

        [Test]
        public void ForgedWorldStateFromAClient_IsNeverAcceptedOrRelayed()
        {
            using (var s = new Scenario())
            {
                var forged = new WorldRecord(Scope, 999, 1, WorldObjectKind.Damage, 3, 1, "Airframe", new byte[] { 0 });
                s.Connections[1].SendReliable(1, WorldCodec.Record(forged));
                s.Connections[2].Router.Route(2, WorldCodec.Record(forged));
                s.Pump(20);
                Assert.IsEmpty(s.Channels[0].World.Objects);
                Assert.IsEmpty(s.Channels[2].World.Objects);
                Assert.That(s.Channels[0].RejectedFrames, Is.GreaterThan(0));
                Assert.That(s.Channels[2].RejectedFrames, Is.GreaterThan(0));
            }
        }

        [Test]
        public void PendingMotionIsCoalescedAndLargeRepairReachesBothClients()
        {
            using (var s = new Scenario())
            {
                var ids = Enumerable.Range(0, 200).Select(i => s.Channels[0].World.Create(
                    WorldObjectKind.Vehicle, 1, 0, "T72", new byte[400]).Id).ToArray();
                var payload = new byte[400]; payload[0] = 99;
                foreach (ulong id in ids)
                    for (int version = 0; version < 10; version++) s.Channels[0].World.Update(id, payload);
                s.Pump(4);
                Assert.That(s.Channels[1].World.Objects.Count, Is.GreaterThan(0));
                Assert.That(s.Channels[2].World.Objects.Count, Is.GreaterThan(0), "A busy first peer must not starve the observer");
                s.Pump(26);
                foreach (var c in s.Channels.Skip(1))
                {
                    Assert.AreEqual(ids.Length, c.World.Objects.Count);
                    foreach (var record in c.World.Objects.Values) Assert.AreEqual(99, record.Payload[0]);
                }
                Assert.That(s.Channels[0].RecordsSent, Is.LessThan(2000), "Superseded unsent poses should not flood the wire");
            }
        }

        [Test]
        public void CodecRejectsEveryTruncatedRecordAndTrailingBytes()
        {
            var source = new WorldRecord(Scope, 1, 7, WorldObjectKind.Munition, 2, 3, "AIM82B", new byte[] { 1, 2, 3 });
            byte[] bytes = WorldCodec.Record(source);
            for (int length = 0; length < bytes.Length; length++)
                Assert.IsNull(WorldCodec.ReadRecord(bytes.Take(length).ToArray()), "length=" + length);
            Assert.IsNull(WorldCodec.ReadRecord(bytes.Concat(new byte[] { 0 }).ToArray()));
            var decoded = WorldCodec.ReadRecord(bytes);
            Assert.AreEqual(source.Scope, decoded.Scope);
            Assert.AreEqual(source.Owner, decoded.Owner);
            Assert.AreEqual(source.Life, decoded.Life);
            Assert.AreEqual(source.Version, decoded.Version);
            CollectionAssert.AreEqual(source.Payload, decoded.Payload);
        }

        [Test]
        public void CompactWorldInventory_RunLengthEncodesStaticMapObjectsAndRejectsCorruption()
        {
            var objects = new System.Collections.Generic.List<WorldVersion>
            {
                new WorldVersion(1, 140),
                new WorldVersion(2, 138),
                new WorldVersion(3, 5)
            };
            for (ulong id = 4; id <= 453; id++) objects.Add(new WorldVersion(id, 1));
            var inventory = new WorldInventory
            {
                Scope = Scope,
                Sequence = 9,
                HighWater = 453,
                Objects = objects.ToArray()
            };

            byte[] frame = WorldCodec.Inventory(inventory);
            // Previously 453 * 12 + 29 = 5,465 bytes (5 reliable fragments).
            // Run-length encoding packs all 450 static buildings into one 14-byte run.
            Assert.That(frame.Length, Is.LessThan(120), "Static map inventory must fit in a single tiny UDP frame");

            var decoded = WorldCodec.ReadInventory(frame);
            Assert.IsNotNull(decoded);
            Assert.AreEqual(inventory.Scope, decoded.Scope);
            Assert.AreEqual(inventory.Sequence, decoded.Sequence);
            Assert.AreEqual(inventory.HighWater, decoded.HighWater);
            Assert.AreEqual(inventory.Objects.Length, decoded.Objects.Length);
            for (int i = 0; i < inventory.Objects.Length; i++)
            {
                Assert.AreEqual(inventory.Objects[i].Id, decoded.Objects[i].Id);
                Assert.AreEqual(inventory.Objects[i].Version, decoded.Objects[i].Version);
            }

            for (int length = 0; length < frame.Length; length++)
                Assert.IsNull(WorldCodec.ReadInventory(frame.Take(length).ToArray()), "length=" + length);
            Assert.IsNull(WorldCodec.ReadInventory(frame.Concat(new byte[] { 0 }).ToArray()));
        }

        [Test]
        public void OwnerAircraftPoseUpdates_ThrottlePurePoseEchoWhileMetadataAndObserversDeliverImmediately()
        {
            WorldActorState MakeActor(ulong owner, double x, int gunAmmo, bool alive = true) => new WorldActorState
            {
                Alive = alive,
                LoadoutEpoch = 1,
                Loadout = "Air Superiority",
                GunAmmo = gunAmmo,
                Flares = 120,
                Chaff = 30,
                AmmoBelt = "Mixed",
                AmmoBeltCursor = 0,
                Stores = new[]
                {
                    new WorldStoreSlot { Station = 1, Type = "AIM82B", Count = 1 },
                    new WorldStoreSlot { Station = 2, Type = "AIM82B", Count = 1 },
                    new WorldStoreSlot { Station = 3, Type = "AIM82B", Count = 1 },
                    new WorldStoreSlot { Station = 4, Type = "AIM82B", Count = 1 }
                },
                Motion = new AircraftStatePacket { PlayerId = owner, PosX = x, RotW = 1, Timestamp = (float)x }
            };

            using (var s = new Scenario())
            {
                var created = s.Channels[0].World.Create(WorldObjectKind.Aircraft, 2, 1, "AV8B", MakeActor(2, 1, 300).Serialize());
                s.Pump(5);
                Assert.AreEqual(1u, s.Channels[1].World.Objects[created.Id].Version);
                Assert.AreEqual(1u, s.Channels[2].World.Objects[created.Id].Version);

                // 30 pure pose updates for peer 2 over 0.6s (well within the 2s inventory window):
                // observer (peer 3) receives live updates immediately; owner (peer 2) is NOT echoed 30x.
                for (int i = 2; i <= 31; i++)
                {
                    s.Channels[0].World.Update(created.Id, MakeActor(2, i, 300).Serialize());
                    s.Pump(1);
                }
                s.Pump(2);
                Assert.AreEqual(31u, s.Channels[2].World.Objects[created.Id].Version, "Observer must still receive every live pose");
                Assert.AreEqual(1u, s.Channels[1].World.Objects[created.Id].Version, "Owner must not receive 60Hz pure-pose bounce-back");

                // Authoritative metadata change (ammo drop) must deliver immediately to owner!
                s.Channels[0].World.Update(created.Id, MakeActor(2, 32, 298).Serialize());
                s.Pump(4);
                Assert.AreEqual(32u, s.Channels[1].World.Objects[created.Id].Version);
                Assert.AreEqual(298, WorldActorState.Deserialize(s.Channels[1].World.Objects[created.Id].Payload).GunAmmo);

                // More pure pose updates followed by the 2s inventory tick: owner converges via heartbeat without repair chatter.
                long repairsBeforeHeartbeat = s.Channels[1].RepairRecordsRequested;
                for (int i = 33; i <= 40; i++)
                {
                    s.Channels[0].World.Update(created.Id, MakeActor(2, i, 298).Serialize());
                    s.Pump(1);
                }
                s.Pump(110);
                Assert.AreEqual(40u, s.Channels[1].World.Objects[created.Id].Version);
                Assert.AreEqual(repairsBeforeHeartbeat, s.Channels[1].RepairRecordsRequested);
            }
        }

        [Test]
        public void StreamingAircraftInFlightDelta_DefersAndCancelsSpuriousRepairs_WhileStalledStreamRepairs()
        {
            bool dropHost = false;
            using (var s = new Scenario(new PacketChaosSettings
            {
                DecidePacket = p => new PacketChaosDecision { Drop = dropHost && p.SourcePeerId == 1 }
            }))
            {
                var record = s.Channels[0].World.Create(WorldObjectKind.Aircraft, 1, 1, "AV8B", new byte[] { 1 });
                s.Pump(5);
                // Establish active streaming on client (>2 accepted frames within 0.25s).
                s.Channels[0].World.Update(record.Id, new byte[] { 2 });
                s.Pump(2);
                s.Channels[0].World.Update(record.Id, new byte[] { 3 });
                s.Pump(2);
                Assert.AreEqual(3u, s.Channels[1].World.Objects[record.Id].Version);
                long repairsBefore = s.Channels[1].RepairRecordsRequested;

                // Feed an inventory 2 versions ahead (simulating 2 unreliable pose packets still in flight).
                var ahead = new WorldInventory
                {
                    Scope = Scope,
                    Sequence = 99,
                    HighWater = record.Id,
                    Objects = new[] { new WorldVersion(record.Id, 5) }
                };
                s.Connections[1].Router.Route(1, WorldCodec.Inventory(ahead));
                Assert.AreEqual(repairsBefore, s.Channels[1].RepairRecordsRequested, "Small in-flight delta on actively streaming aircraft should defer briefly");

                // Next live pose arrives within 0.25s and cancels the deferred repair completely!
                s.Connections[1].Router.Route(1, WorldCodec.Record(new WorldRecord(Scope, record.Id, 5, WorldObjectKind.Aircraft, 1, 1, "AV8B", new byte[] { 5 })));
                s.Pump(20);
                Assert.AreEqual(repairsBefore, s.Channels[1].RepairRecordsRequested, "Live stream catching up must cancel the deferred repair");

                // Refresh active-stream recency, then drop Host's unreliable v7 update so the stream stalls at v6.
                s.Connections[1].Router.Route(1, WorldCodec.Record(new WorldRecord(Scope, record.Id, 6, WorldObjectKind.Aircraft, 1, 1, "AV8B", new byte[] { 6 })));
                dropHost = true;
                s.Channels[0].World.Update(record.Id, new byte[] { 4 });
                s.Channels[0].World.Update(record.Id, new byte[] { 5 });
                s.Channels[0].World.Update(record.Id, new byte[] { 6 });
                s.Channels[0].World.Update(record.Id, new byte[] { 7 });
                s.Pump(3); // Drain and drop v7 on the wire.
                dropHost = false;
                Assert.AreEqual(6u, s.Channels[1].World.Objects[record.Id].Version);

                // Inventory advertises v7: defers initially while stream was recently active, then repairs after 0.25s!
                var stalledInv = new WorldInventory
                {
                    Scope = Scope,
                    Sequence = 100,
                    HighWater = record.Id,
                    Objects = new[] { new WorldVersion(record.Id, 7) }
                };
                s.Connections[1].Router.Route(1, WorldCodec.Inventory(stalledInv));
                Assert.AreEqual(repairsBefore, s.Channels[1].RepairRecordsRequested);
                s.Pump(25); // 0.5s > 0.25s defer window -> repair request fires and host replies reliably!
                Assert.That(s.Channels[1].RepairRecordsRequested, Is.GreaterThan(repairsBefore));
                Assert.AreEqual(7u, s.Channels[1].World.Objects[record.Id].Version);
                Assert.AreEqual(7, s.Channels[1].World.Objects[record.Id].Payload[0]);
            }
        }

        [Test]
        public void BulkStaticMapBirths_DrainBeforeInventoryBroadcastWithZeroSpuriousRepairs()
        {
            using (var s = new Scenario())
            {
                // Simulate ActionIsland2 map initialization creating 450 static buildings in one tick
                // (more than a single frame's 32KB drain budget).
                var payload = new byte[120];
                for (int i = 0; i < 450; i++)
                    s.Channels[0].World.Create(WorldObjectKind.MapChange, 1, 0, "map-damage", payload);

                s.Pump(130); // Drain all 450 births plus a full 2-second inventory cycle.
                foreach (var client in s.Channels.Skip(1))
                {
                    Assert.AreEqual(450, client.World.Objects.Count);
                    Assert.AreEqual(0, client.RepairRecordsRequested,
                        "WorldInventory must not overtake unsent reliable births queued in the same burst");
                }
            }
        }

        [Test]
        public void HostAircraftPriorityQueue_DeliversLiveFlightPosesAheadOfBulkMapBacklog()
        {
            using (var s = new Scenario())
            {
                // Queue 400 bulk map records (exceeding a single 32 KB frame budget) BEFORE creating a live aircraft.
                var bulkPayload = new byte[200];
                for (int i = 0; i < 400; i++)
                    s.Channels[0].World.Create(WorldObjectKind.MapChange, 1, 0, "map-damage", bulkPayload);

                var jet = s.Channels[0].World.Create(WorldObjectKind.Aircraft, 1, 1, "AV8B", new byte[] { 55 });

                // Pump just 2 frames: not all 400 map objects have drained yet,
                // but the prioritized Aircraft record MUST have arrived already!
                s.Pump(2);
                Assert.IsTrue(s.Channels[1].World.Objects.ContainsKey(jet.Id),
                    "Aircraft birth/pose was stuck behind bulk MapChange backlog!");
                Assert.IsTrue(s.Channels[2].World.Objects.ContainsKey(jet.Id));
                Assert.That(s.Channels[1].World.Objects.Count, Is.LessThan(401),
                    "Bulk map backlog should still be draining while Aircraft is already delivered");
            }
        }

        [Test]
        public void HostMunitionPriorityQueue_DeliversActiveMissilesAheadOfBulkMapBacklog()
        {
            using (var s = new Scenario())
            {
                var bulkPayload = new byte[200];
                for (int i = 0; i < 400; i++)
                    s.Channels[0].World.Create(WorldObjectKind.MapChange, 1, 0, "map-damage", bulkPayload);

                var missile = s.Channels[0].World.Create(WorldObjectKind.Munition, 1, 1, "AIM9L", new byte[] { 77 });

                s.Pump(2);
                Assert.IsTrue(s.Channels[1].World.Objects.ContainsKey(missile.Id),
                    "Guided Munition birth/tracking update was stuck behind bulk MapChange backlog!");
                Assert.IsTrue(s.Channels[2].World.Objects.ContainsKey(missile.Id));
                Assert.That(s.Channels[1].World.Objects.Count, Is.LessThan(401),
                    "Bulk map backlog should still be draining while live Munition is already delivered");
            }
        }

        [Test]
        public void OversizedUnreliableWorldRecord_AutoPromotesToReliableFragmentation()
        {
            using (var s = new Scenario())
            {
                var vehicle = s.Channels[0].World.Create(WorldObjectKind.Vehicle, 1, 0, "SA2", new byte[] { 1 });
                s.Pump(5);
                Assert.AreEqual(1u, s.Channels[1].World.Objects[vehicle.Id].Version);

                // Version 2 is normally unreliable, but 2,500 bytes exceeds UDP MTU (1,200 B).
                // WorldSyncChannel must auto-promote it to reliable fragmentation so it arrives intact.
                var largePayload = new byte[2500];
                for (int i = 0; i < largePayload.Length; i++) largePayload[i] = (byte)(i % 251);
                s.Channels[0].World.Update(vehicle.Id, largePayload);

                s.Pump(15);
                Assert.AreEqual(2u, s.Channels[1].World.Objects[vehicle.Id].Version);
                CollectionAssert.AreEqual(largePayload, s.Channels[1].World.Objects[vehicle.Id].Payload);
            }
        }

        [Test]
        public void RepairRequestFlood_IsRateLimitedPerPeerWithoutStarvingOtherPeers()
        {
            using (var s = new Scenario())
            {
                var ids = Enumerable.Range(0, 64).Select(i =>
                    s.Channels[0].World.Create(WorldObjectKind.Vehicle, 1, 0, "T72", new byte[128]).Id).ToArray();
                s.Pump(15);

                // Peer 2 floods 20 full 64-ID repair requests (1,280 IDs) in a single tick (> 512 token bucket).
                byte[] floodFrame = WorldCodec.Request(Scope, ids);
                for (int i = 0; i < 20; i++)
                    s.Connections[0].Router.Route(2, floodFrame);

                Assert.That(s.Channels[0].RateLimitedRepairIds, Is.GreaterThan(0),
                    "Repair flood must hit the per-peer token bucket limit");

                // Meanwhile Peer 3 must still receive a brand-new Aircraft update immediately!
                var jet = s.Channels[0].World.Create(WorldObjectKind.Aircraft, 1, 1, "AV8B", new byte[] { 77 });
                s.Pump(3);
                Assert.IsTrue(s.Channels[2].World.Objects.ContainsKey(jet.Id),
                    "Peer 2 repair flood starved Peer 3!");
            }
        }

        [Test]
        public void EmptyHostWorld_SkipsPeriodicInventorySerialization()
        {
            int sentCount = 0;
            var harness = new FakeNetworkHarness(new PacketChaosSettings
            {
                DecidePacket = _ => { sentCount++; return null; }
            });
            using (var hostConn = new ConnectionManager(harness.CreateHost(1)))
            {
                hostConn.HostSession("Empty", 7999);
                using (var ch = new WorldSyncChannel(hostConn.Session, hostConn, Scope))
                {
                    ch.World.Create(WorldObjectKind.MapChange, 1, 0, "map-damage", new byte[] { 1 });
                    for (int i = 0; i < 200; i++) // 4 seconds with 0 connected peers
                    {
                        harness.AdvanceFrame(0.02);
                        hostConn.Update(0.02f);
                        ch.Update(0.02f);
                    }
                    Assert.AreEqual(0, sentCount, "Host with 0 peers must not serialize or broadcast WorldInventory");
                }
            }
        }
    }
}
