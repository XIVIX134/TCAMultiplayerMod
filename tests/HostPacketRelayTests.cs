using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Tests.TestDoubles;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class HostPacketRelayTests
    {
        [OneTimeSetUp]
        public void SetUpLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("Test"));
        }

        [Test]
        public void HostRelay_RejectsCampaignMissileOwnershipClaimedByClient()
        {
            var network = new FakeNetworkHarness();
            using (var host = new ConnectionManager(network.CreateHost(1)))
            using (var client = new ConnectionManager(network.CreateClient(2)))
            using (var observer = new ConnectionManager(network.CreateClient(3)))
            {
                host.HostSession("Host", 7777);
                client.JoinSession("127.0.0.1", 7777);
                observer.JoinSession("127.0.0.1", 7777);
                Pump(network, host, client, observer);
                using (new HostPacketRelay(host.Session, host, host.Router))
                {
                    int received = 0;
                    observer.Router.Register(PacketType.MissileLaunch, (_, __) => received++);
                    var launch = new MissileLaunchPacket
                    {
                        ShooterId = 2, OwnerTargetId = NetworkTargetId.FromCampaignEntity(42),
                        MissileInstanceId = 1, MissileType = "V750", HasFlightState = true
                    };
                    client.BroadcastReliable(PacketSerializer.Serialize(PacketType.MissileLaunch,
                        PacketSerializer.SerializeMissileLaunch(launch)));
                    Pump(network, host, client, observer);
                    Assert.That(received, Is.Zero, "A client cannot impersonate a host-owned SAM.");
                    launch.OwnerTargetId = 2;
                    client.BroadcastReliable(PacketSerializer.Serialize(PacketType.MissileLaunch,
                        PacketSerializer.SerializeMissileLaunch(launch)));
                    Pump(network, host, client, observer);
                    Assert.That(received, Is.EqualTo(1), "Player-owned launches must still be relayed.");
                }
            }
        }

        [Test]
        public void HostRelay_RelaysClientAircraftState_ToOtherClientsOnly()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var firstClientTransport = network.CreateClient(2);
            var secondClientTransport = network.CreateClient(3);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var firstClientConnection = new ConnectionManager(firstClientTransport))
            using (var secondClientConnection = new ConnectionManager(secondClientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                firstClientConnection.JoinSession("127.0.0.1", 7777);
                secondClientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                using (new HostPacketRelay(hostConnection.Session, hostConnection, hostConnection.Router))
                {
                    int firstClientReceives = 0;
                    AircraftStatePacket relayed = default;
                    secondClientConnection.Router.Register(PacketType.AircraftState, (_, raw) =>
                    {
                        var (_, payload) = PacketSerializer.Deserialize(raw);
                        relayed = PacketSerializer.DeserializeAircraftState(payload);
                    });
                    firstClientConnection.Router.Register(PacketType.AircraftState, (_, __) => firstClientReceives++);

                    var state = new AircraftStatePacket
                    {
                        PlayerId = 2,
                        // Within the aircraft-type send window (seq < 20) so the
                        // compact format carries the type string end-to-end.
                        SequenceNumber = 7,
                        AircraftType = "AV8B",
                        RotW = 1f,
                        Timestamp = 12.5f
                    };
                    var frame = PacketSerializer.Serialize(
                        PacketType.AircraftState,
                        PacketSerializer.SerializeAircraftState(state));

                    firstClientConnection.BroadcastUnreliable(frame);
                    Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                    Assert.AreEqual(0, firstClientReceives);
                    Assert.AreEqual(2UL, relayed.PlayerId);
                    Assert.AreEqual(7u, relayed.SequenceNumber);
                    Assert.AreEqual("AV8B", relayed.AircraftType);
                    Assert.AreEqual(12.5f, relayed.Timestamp, 0.001f);
                }
            }
        }

        [Test]
        public void HostRelay_RejectsClientAircraftState_ForDifferentPlayerId()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var firstClientTransport = network.CreateClient(2);
            var secondClientTransport = network.CreateClient(3);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var firstClientConnection = new ConnectionManager(firstClientTransport))
            using (var secondClientConnection = new ConnectionManager(secondClientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                firstClientConnection.JoinSession("127.0.0.1", 7777);
                secondClientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                using (new HostPacketRelay(hostConnection.Session, hostConnection, hostConnection.Router))
                {
                    int relayedCount = 0;
                    secondClientConnection.Router.Register(PacketType.AircraftState, (_, __) => relayedCount++);

                    var state = new AircraftStatePacket
                    {
                        PlayerId = 3,
                        SequenceNumber = 42,
                        AircraftType = "AV8B",
                        RotW = 1f,
                        Timestamp = 12.5f
                    };
                    var frame = PacketSerializer.Serialize(
                        PacketType.AircraftState,
                        PacketSerializer.SerializeAircraftState(state));

                    firstClientConnection.BroadcastUnreliable(frame);
                    Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                    Assert.AreEqual(0, relayedCount);
                }
            }
        }

        [Test]
        public void HostRelay_RelaysClientRadarLockLost_WhenLockerMatchesSender()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var firstClientTransport = network.CreateClient(2);
            var secondClientTransport = network.CreateClient(3);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var firstClientConnection = new ConnectionManager(firstClientTransport))
            using (var secondClientConnection = new ConnectionManager(secondClientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                firstClientConnection.JoinSession("127.0.0.1", 7777);
                secondClientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                using (new HostPacketRelay(hostConnection.Session, hostConnection, hostConnection.Router))
                {
                    RadarLockPacket relayed = default;
                    secondClientConnection.Router.Register(PacketType.RadarLockLost, (_, raw) =>
                    {
                        var (_, payload) = PacketSerializer.Deserialize(raw);
                        relayed = PacketSerializer.DeserializeRadarLock(payload);
                    });

                    var packet = new RadarLockPacket
                    {
                        LockerId = 2,
                        TargetId = 3,
                        IsLocked = false,
                        LockType = 0
                    };
                    var frame = PacketSerializer.Serialize(
                        PacketType.RadarLockLost,
                        PacketSerializer.SerializeRadarLock(packet));

                    firstClientConnection.BroadcastUnreliable(frame);
                    Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                    Assert.AreEqual(2UL, relayed.LockerId);
                    Assert.AreEqual(3UL, relayed.TargetId);
                    Assert.IsFalse(relayed.IsLocked);
                }
            }
        }

        [Test]
        public void HostRelay_RejectsTruncatedAircraftStateFrame()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var firstClientTransport = network.CreateClient(2);
            var secondClientTransport = network.CreateClient(3);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var firstClientConnection = new ConnectionManager(firstClientTransport))
            using (var secondClientConnection = new ConnectionManager(secondClientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                firstClientConnection.JoinSession("127.0.0.1", 7777);
                secondClientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                using (new HostPacketRelay(hostConnection.Session, hostConnection, hostConnection.Router))
                {
                    int relayedCount = 0;
                    secondClientConnection.Router.Register(PacketType.AircraftState, (_, __) => relayedCount++);

                    // Type byte plus a payload too short to contain the sender
                    // identity ulong — must fail closed and never be relayed.
                    var truncatedFrame = new byte[] { (byte)PacketType.AircraftState, 0x01, 0x02, 0x03 };

                    firstClientConnection.BroadcastUnreliable(truncatedFrame);
                    Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                    Assert.AreEqual(0, relayedCount);
                }
            }
        }

        [Test]
        public void HostRelay_RelaysMissilePositionSync_WhenShooterMatchesSender()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var firstClientTransport = network.CreateClient(2);
            var secondClientTransport = network.CreateClient(3);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var firstClientConnection = new ConnectionManager(firstClientTransport))
            using (var secondClientConnection = new ConnectionManager(secondClientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                firstClientConnection.JoinSession("127.0.0.1", 7777);
                secondClientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                using (new HostPacketRelay(hostConnection.Session, hostConnection, hostConnection.Router))
                {
                    MissilePositionSyncPacket relayed = default;
                    int relayedCount = 0;
                    secondClientConnection.Router.Register(PacketType.MissilePositionSync, (_, raw) =>
                    {
                        relayedCount++;
                        var (_, payload) = PacketSerializer.Deserialize(raw);
                        relayed = PacketSerializer.DeserializeMissilePositionSync(payload);
                    });

                    var packet = new MissilePositionSyncPacket
                    {
                        MissileInstanceId = 7,
                        PosX = 100.0,
                        PosY = 200.0,
                        PosZ = 300.0,
                        VelX = 1f,
                        VelY = 2f,
                        VelZ = 3f,
                        IsActive = true,
                        MotorActive = true,
                        ShooterId = 2
                    };
                    var frame = PacketSerializer.Serialize(
                        PacketType.MissilePositionSync,
                        PacketSerializer.SerializeMissilePositionSync(packet));

                    firstClientConnection.BroadcastUnreliable(frame);
                    Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                    Assert.AreEqual(1, relayedCount);
                    Assert.AreEqual(2UL, relayed.ShooterId);
                    Assert.AreEqual(7, relayed.MissileInstanceId);
                }
            }
        }

        [Test]
        public void HostRelay_RejectsMissilePositionSync_WithSpoofedShooterId()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var firstClientTransport = network.CreateClient(2);
            var secondClientTransport = network.CreateClient(3);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var firstClientConnection = new ConnectionManager(firstClientTransport))
            using (var secondClientConnection = new ConnectionManager(secondClientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                firstClientConnection.JoinSession("127.0.0.1", 7777);
                secondClientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                using (new HostPacketRelay(hostConnection.Session, hostConnection, hostConnection.Router))
                {
                    int relayedCount = 0;
                    secondClientConnection.Router.Register(PacketType.MissilePositionSync, (_, __) => relayedCount++);

                    // Sender is peer 2, but the packet claims peer 3 fired it.
                    var packet = new MissilePositionSyncPacket
                    {
                        MissileInstanceId = 7,
                        IsActive = true,
                        ShooterId = 3
                    };
                    var frame = PacketSerializer.Serialize(
                        PacketType.MissilePositionSync,
                        PacketSerializer.SerializeMissilePositionSync(packet));

                    firstClientConnection.BroadcastUnreliable(frame);
                    Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                    Assert.AreEqual(0, relayedCount);
                }
            }
        }

        [Test]
        public void HostRelay_RelaysDamageDealt_WhenAttackerMatchesSender()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var firstClientTransport = network.CreateClient(2);
            var secondClientTransport = network.CreateClient(3);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var firstClientConnection = new ConnectionManager(firstClientTransport))
            using (var secondClientConnection = new ConnectionManager(secondClientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                firstClientConnection.JoinSession("127.0.0.1", 7777);
                secondClientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                using (new HostPacketRelay(hostConnection.Session, hostConnection, hostConnection.Router))
                {
                    int relayedCount = 0;
                    DamagePacket relayed = default;
                    secondClientConnection.Router.Register(PacketType.DamageDealt, (_, raw) =>
                    {
                        relayedCount++;
                        var (_, payload) = PacketSerializer.Deserialize(raw);
                        relayed = PacketSerializer.DeserializeDamage(payload);
                    });

                    // Sender is peer 2 and the packet claims peer 2 dealt the damage:
                    // the AttackerId at payload offset 8 must match and be relayed.
                    var packet = new DamagePacket
                    {
                        VictimId = 3,
                        AttackerId = 2,
                        Damage = 25,
                        Penetration = 10,
                        DamageType = DamageApplicationType.Impact,
                        HitPosX = 100.0,
                        HitPosY = 200.0,
                        HitPosZ = 300.0,
                        WeaponName = "M61"
                    };
                    var frame = PacketSerializer.Serialize(
                        PacketType.DamageDealt,
                        PacketSerializer.SerializeDamage(packet));

                    firstClientConnection.BroadcastUnreliable(frame);
                    Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                    Assert.AreEqual(1, relayedCount);
                    Assert.AreEqual(3UL, relayed.VictimId);
                    Assert.AreEqual(2UL, relayed.AttackerId);
                    Assert.AreEqual(25, relayed.Damage);
                    Assert.AreEqual("M61", relayed.WeaponName);
                }
            }
        }

        [Test]
        public void HostRelay_RejectsDamageDealt_WithSpoofedAttackerId()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var firstClientTransport = network.CreateClient(2);
            var secondClientTransport = network.CreateClient(3);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var firstClientConnection = new ConnectionManager(firstClientTransport))
            using (var secondClientConnection = new ConnectionManager(secondClientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                firstClientConnection.JoinSession("127.0.0.1", 7777);
                secondClientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                using (new HostPacketRelay(hostConnection.Session, hostConnection, hostConnection.Router))
                {
                    int relayedCount = 0;
                    secondClientConnection.Router.Register(PacketType.DamageDealt, (_, __) => relayedCount++);

                    // Sender is peer 2, but the packet claims peer 3 dealt the
                    // damage. Note VictimId (payload offset 0) is the sender's
                    // id — the relay must check AttackerId at offset 8 instead.
                    var packet = new DamagePacket
                    {
                        VictimId = 2,
                        AttackerId = 3,
                        Damage = 25,
                        DamageType = DamageApplicationType.Impact,
                        WeaponName = "M61"
                    };
                    var frame = PacketSerializer.Serialize(
                        PacketType.DamageDealt,
                        PacketSerializer.SerializeDamage(packet));

                    firstClientConnection.BroadcastUnreliable(frame);
                    Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                    Assert.AreEqual(0, relayedCount);
                }
            }
        }

        [Test]
        public void HostRelay_RejectsRuntDamageDealtFrame_EvenWithMatchingAttackerId()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var firstClientTransport = network.CreateClient(2);
            var secondClientTransport = network.CreateClient(3);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var firstClientConnection = new ConnectionManager(firstClientTransport))
            using (var secondClientConnection = new ConnectionManager(secondClientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                firstClientConnection.JoinSession("127.0.0.1", 7777);
                secondClientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                using (new HostPacketRelay(hostConnection.Session, hostConnection, hostConnection.Router))
                {
                    int relayedCount = 0;
                    secondClientConnection.Router.Register(PacketType.DamageDealt, (_, __) => relayedCount++);

                    // Runt frame: carries a readable, matching AttackerId at
                    // payload offset 8, but is far shorter than the smallest
                    // valid DamagePacket — the minimum-length gate must stop
                    // it from being fanned out.
                    var runtFrame = new byte[1 + 16];
                    runtFrame[0] = (byte)PacketType.DamageDealt;
                    System.BitConverter.GetBytes(3UL).CopyTo(runtFrame, 1); // VictimId
                    System.BitConverter.GetBytes(2UL).CopyTo(runtFrame, 9); // AttackerId == sender

                    firstClientConnection.BroadcastUnreliable(runtFrame);
                    Pump(network, hostConnection, firstClientConnection, secondClientConnection);

                    Assert.AreEqual(0, relayedCount);
                }
            }
        }

        [Test]
        public void HostRelay_FansOutAircraftState_FromOneClientToSixOtherPeers()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var clientTransports = new FakeNetworkTransport[7];
            var clientConnections = new ConnectionManager[7];

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            {
                try
                {
                    hostConnection.HostSession("Host", 7777);

                    for (int i = 0; i < clientConnections.Length; i++)
                    {
                        clientTransports[i] = network.CreateClient((ulong)(i + 2));
                        clientConnections[i] = new ConnectionManager(clientTransports[i]);
                        clientConnections[i].JoinSession("127.0.0.1", 7777);
                    }

                    Pump(network, hostConnection, clientConnections);

                    using (new HostPacketRelay(hostConnection.Session, hostConnection, hostConnection.Router))
                    {
                        var receiveCounts = new int[7];
                        for (int i = 0; i < clientConnections.Length; i++)
                        {
                            int index = i;
                            clientConnections[i].Router.Register(PacketType.AircraftState, (_, __) => receiveCounts[index]++);
                        }

                        var state = new AircraftStatePacket
                        {
                            PlayerId = 2,
                            SequenceNumber = 99,
                            AircraftType = "AV8B",
                            RotW = 1f
                        };
                        var frame = PacketSerializer.Serialize(
                            PacketType.AircraftState,
                            PacketSerializer.SerializeAircraftState(state));

                        clientConnections[0].BroadcastUnreliable(frame);
                        Pump(network, hostConnection, clientConnections);

                        Assert.AreEqual(0, receiveCounts[0], "Sender should not receive its own relayed state.");
                        for (int i = 1; i < receiveCounts.Length; i++)
                            Assert.AreEqual(1, receiveCounts[i], $"Peer {i + 2} should receive relayed state.");
                    }
                }
                finally
                {
                    foreach (var connection in clientConnections)
                        connection?.Dispose();
                }
            }
        }

        private static void Pump(
            FakeNetworkHarness network,
            ConnectionManager hostConnection,
            ConnectionManager firstClientConnection,
            ConnectionManager secondClientConnection)
        {
            network.AdvanceFrame();
            hostConnection.Update(1f / 60f);
            firstClientConnection.Update(1f / 60f);
            secondClientConnection.Update(1f / 60f);
        }

        private static void Pump(
            FakeNetworkHarness network,
            ConnectionManager hostConnection,
            ConnectionManager[] clientConnections)
        {
            network.AdvanceFrame();
            hostConnection.Update(1f / 60f);
            foreach (var connection in clientConnections)
                connection.Update(1f / 60f);
        }
    }
}
