using System;
using System.Collections.Generic;
using System.Text;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Api;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class ModdingApiTests
    {
        [SetUp]
        public void SetUp()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("ModdingApiTests"));
            TcampApi.ResetForTests();
        }

        [TearDown]
        public void TearDown()
        {
            TcampApi.ResetForTests();
        }

        // ── Pillar 1: Session, Role & Lifecycle ─────────────────────────────

        [Test]
        public void PhaseMapping_CoversAllGameStates()
        {
            Assert.AreEqual(TcampPhase.Disconnected, TcampApi.MapPhase(GameState.Disconnected));
            Assert.AreEqual(TcampPhase.Lobby, TcampApi.MapPhase(GameState.HostingLobby));
            Assert.AreEqual(TcampPhase.Lobby, TcampApi.MapPhase(GameState.ClientLobby));
            Assert.AreEqual(TcampPhase.Lobby, TcampApi.MapPhase(GameState.ReturningToLobby));
            Assert.AreEqual(TcampPhase.Loading, TcampApi.MapPhase(GameState.Loading));
            Assert.AreEqual(TcampPhase.Spawning, TcampApi.MapPhase(GameState.Spawning));
            Assert.AreEqual(TcampPhase.InGame, TcampApi.MapPhase(GameState.InGame));
            Assert.AreEqual(TcampPhase.Respawning, TcampApi.MapPhase(GameState.Respawning));
            Assert.AreEqual(TcampPhase.CatchingUp, TcampApi.MapPhase(GameState.CatchingUp));
        }

        [Test]
        public void SessionQueriesAndLifecycleEvents_FireFaultIsolatedAndStayPaired()
        {
            Assert.AreEqual(2, TcampApi.ApiVersion);
            Assert.IsFalse(TcampApi.InSession);
            Assert.IsFalse(TcampApi.IsHost);
            Assert.AreEqual(0UL, TcampApi.LocalPeerId);
            Assert.AreEqual(TcampPhase.Disconnected, TcampApi.Phase);
            Assert.IsFalse(TcampApi.TryGetLocalPlayer(out _));

            var startedSessions = new List<ulong>();
            int endedCount = 0;
            var joined = new List<ulong>();
            var left = new List<ulong>();
            var matches = new List<uint>();

            // Inject throwing subscribers ahead of healthy subscribers to verify fault isolation.
            TcampApi.OnSessionStarted += _ => throw new InvalidOperationException("boom-start");
            TcampApi.OnSessionStarted += sid => startedSessions.Add(sid);
            TcampApi.OnSessionEnded += () => throw new InvalidOperationException("boom-end");
            TcampApi.OnSessionEnded += () => endedCount++;
            TcampApi.OnPeerJoined += _ => throw new InvalidOperationException("boom-join");
            TcampApi.OnPeerJoined += peer => joined.Add(peer);
            TcampApi.OnPeerLeft += _ => throw new InvalidOperationException("boom-leave");
            TcampApi.OnPeerLeft += peer => left.Add(peer);
            TcampApi.OnMatchChanged += _ => throw new InvalidOperationException("boom-match");
            TcampApi.OnMatchChanged += mid => matches.Add(mid);

            var network = new FakeNetworkHarness();
            using (var hostConn = new ConnectionManager(network.CreateHost(1)))
            {
                hostConn.HostSession("HostPilot", 7990);
                var session = hostConn.Session;
                TcampApi.BindSession(session, hostConn, null, null, null);

                Assert.IsTrue(TcampApi.InSession);
                Assert.IsTrue(TcampApi.IsHost);
                Assert.AreEqual(1UL, TcampApi.LocalPeerId);
                Assert.AreEqual(session.SessionId, TcampApi.SessionId);
                Assert.AreEqual(TcampPhase.Lobby, TcampApi.Phase);
                Assert.AreEqual(1, startedSessions.Count);
                Assert.AreEqual(session.SessionId, startedSessions[0]);

                var p2 = session.AddPlayer(2, "Wingman");
                p2.SelectedAircraft = "AV8B";
                p2.SelectedLoadout = "Dogfight";
                p2.LifeId = 7;
                p2.LoadoutEpoch = 3;
                p2.IsAlive = true;

                Assert.AreEqual(new[] { 2UL }, joined);
                Assert.IsTrue(TcampApi.TryGetPlayer(2, out var snap));
                Assert.AreEqual("Wingman", snap.PlayerName);
                Assert.AreEqual("AV8B", snap.SelectedAircraft);
                Assert.AreEqual("Dogfight", snap.SelectedLoadout);
                Assert.AreEqual(7u, snap.LifeId);
                Assert.AreEqual(3u, snap.LoadoutEpoch);
                Assert.IsTrue(snap.IsAlive);
                Assert.IsFalse(snap.IsLocal);
                Assert.IsFalse(snap.IsHost);

                var roster = new List<TcampPlayerSnapshot>();
                TcampApi.GetPlayers(roster);
                Assert.AreEqual(2, roster.Count);

                session.MatchId = 5;
                Assert.IsTrue(session.StateMachine.TryTransition(GameState.Loading));
                TcampApi.Tick();
                TcampApi.Tick(); // idempotent
                Assert.AreEqual(new[] { 5u }, matches);

                session.RemovePlayer(2);
                Assert.AreEqual(new[] { 2UL }, left);

                TcampApi.UnbindSession();
                Assert.IsFalse(TcampApi.InSession);
                Assert.AreEqual(1, endedCount);
                TcampApi.UnbindSession(); // second unbind must not double-fire
                Assert.AreEqual(1, endedCount);
            }
        }

        [Test]
        public void UnbindBeforeSessionIdAssigned_DoesNotFireOnSessionEnded()
        {
            int ended = 0;
            TcampApi.OnSessionEnded += () => ended++;

            var network = new FakeNetworkHarness();
            using (var clientConn = new ConnectionManager(network.CreateClient(2)))
            {
                var session = new GameSession(isHost: false) { SessionId = 0 };
                TcampApi.BindSession(session, clientConn, null, null, null);
                TcampApi.UnbindSession();
                Assert.AreEqual(0, ended, "OnSessionEnded must only fire if OnSessionStarted previously fired");
            }
        }

        // ── Pillar 2: Scoped String-Keyed Custom Mod Channels ───────────────

        [Test]
        public void ModChannelCodec_ValidatesFormatAndLengthBounds()
        {
            var payload = new byte[] { 1, 2, 3, 4 };
            Assert.IsTrue(ModChannelManager.TrySerializeFrame(999UL, "music.sync:v1", payload, out byte[] frame));
            Assert.IsTrue(ModChannelManager.TryDeserializeFrame(frame, out ulong sid, out string ch, out byte[] decoded, out _));
            Assert.AreEqual(999UL, sid);
            Assert.AreEqual("music.sync:v1", ch);
            Assert.AreEqual(payload, decoded);

            // Trailing garbage rejected
            var withGarbage = new byte[frame.Length + 1];
            Buffer.BlockCopy(frame, 0, withGarbage, 0, frame.Length);
            Assert.IsFalse(ModChannelManager.TryDeserializeFrame(withGarbage, out _, out _, out _, out _));

            // Truncated frame rejected
            var truncated = new byte[frame.Length - 1];
            Buffer.BlockCopy(frame, 0, truncated, 0, truncated.Length);
            Assert.IsFalse(ModChannelManager.TryDeserializeFrame(truncated, out _, out _, out _, out _));

            // Invalid channel names rejected
            Assert.IsFalse(ModChannelManager.IsValidChannelId(null));
            Assert.IsFalse(ModChannelManager.IsValidChannelId(""));
            Assert.IsFalse(ModChannelManager.IsValidChannelId("has space"));
            Assert.IsFalse(ModChannelManager.IsValidChannelId("bad/slash"));
            Assert.IsFalse(ModChannelManager.IsValidChannelId(new string('a', ModChannelManager.MaxChannelBytes + 1)));
            Assert.IsTrue(ModChannelManager.IsValidChannelId(new string('a', ModChannelManager.MaxChannelBytes)));
        }

        [Test]
        public void ModChannel_HostClientExchange_StarTopology_SessionScoping_AndReconnectPersistence()
        {
            double now = 100.0;
            var hostChannels = new ModChannelManager(() => now);
            var clientChannels = new ModChannelManager(() => now);

            var hostReceived = new List<(ulong Peer, string Text)>();
            var clientReceived = new List<(ulong Peer, string Text)>();

            // Register BEFORE binding session — subscriptions must persist across sessions.
            using var hSubThrow = hostChannels.Register("demo.chat", (_, __) => throw new Exception("bad-handler"));
            using var hSub = hostChannels.Register("demo.chat", (peer, data) =>
                hostReceived.Add((peer, Encoding.UTF8.GetString(data))));
            using var cSub = clientChannels.Register("demo.chat", (peer, data) =>
                clientReceived.Add((peer, Encoding.UTF8.GetString(data))));

            var network = new FakeNetworkHarness(new PacketChaosSettings { MinimumLatencySeconds = 0.01, MaximumLatencySeconds = 0.01 });
            using (var host = new ConnectionManager(network.CreateHost(1)))
            using (var client = new ConnectionManager(network.CreateClient(2)))
            {
                host.HostSession("Host", 7991);
                client.JoinSession("fake", 7991);
                Action pump = () =>
                {
                    for (int i = 0; i < 15; i++)
                    {
                        network.AdvanceFrame(0.02);
                        host.Update(0.02f);
                        client.Update(0.02f);
                    }
                };
                pump();
                client.TryCompleteLobbyWelcome(1, 2, host.Session.SessionId);
                client.Session.LocalPeerId = 2;
                client.Session.AddPlayer(1, "Host");
                client.Session.AddPlayer(2, "Client");
                host.Session.AddPlayer(2, "Client");

                hostChannels.BindSession(host.Session, host);
                clientChannels.BindSession(client.Session, client);

                // Client -> Host succeeds
                Assert.IsTrue(clientChannels.SendToHost("demo.chat", Encoding.UTF8.GetBytes("hello-host"), reliable: true));
                // Client cannot Broadcast or send directly to peer != 1
                Assert.IsFalse(clientChannels.Broadcast("demo.chat", new byte[] { 1 }, null, reliable: true));
                Assert.IsFalse(clientChannels.SendToPeer(3, "demo.chat", new byte[] { 1 }, reliable: true));
                // Oversized payload (> 8192) rejected
                Assert.IsFalse(clientChannels.SendToHost("demo.chat", new byte[ModChannelManager.MaxPayloadBytes + 1], reliable: true));

                // Host -> Client broadcast & direct SendToPeer succeed
                Assert.IsTrue(hostChannels.Broadcast("demo.chat", Encoding.UTF8.GetBytes("hello-all"), null, reliable: true));
                Assert.IsTrue(hostChannels.SendToPeer(2, "demo.chat", Encoding.UTF8.GetBytes("hello-p2"), reliable: true));
                // Host cannot SendToHost
                Assert.IsFalse(hostChannels.SendToHost("demo.chat", new byte[] { 1 }, reliable: true));

                pump();

                Assert.AreEqual(1, hostReceived.Count);
                Assert.AreEqual((2UL, "hello-host"), hostReceived[0]);
                Assert.AreEqual(2, clientReceived.Count);
                Assert.AreEqual((1UL, "hello-all"), clientReceived[0]);
                Assert.AreEqual((1UL, "hello-p2"), clientReceived[1]);

                // Spoofed stale SessionId frame dropped silently
                Assert.IsTrue(ModChannelManager.TrySerializeFrame(host.Session.SessionId + 1, "demo.chat", Encoding.UTF8.GetBytes("stale"), out byte[] staleFrame));
                hostChannels.HandlePacketRaw(2, staleFrame);
                Assert.AreEqual(1, hostReceived.Count, "Stale SessionId must be dropped");

                // Spoofed non-host sender on client dropped silently
                Assert.IsTrue(ModChannelManager.TrySerializeFrame(client.Session.SessionId, "demo.chat", Encoding.UTF8.GetBytes("spoof"), out byte[] spoofedClientFrame));
                clientChannels.HandlePacketRaw(3, spoofedClientFrame);
                Assert.AreEqual(2, clientReceived.Count, "Client must only accept ModApiMessage from Host (peer 1)");

                // Unbind and rebind: persistent handler still receives on new session
                hostChannels.UnbindSession();
                hostChannels.BindSession(host.Session, host);
                Assert.IsTrue(clientChannels.SendToHost("demo.chat", Encoding.UTF8.GetBytes("after-rebind"), reliable: true));
                pump();
                Assert.AreEqual(2, hostReceived.Count);
                Assert.AreEqual((2UL, "after-rebind"), hostReceived[1]);
            }
        }

        [Test]
        public void ModChannel_PerPeerRateLimit_CapsBurstAndResetsAfterWindow()
        {
            double now = 10.0;
            var hostChannels = new ModChannelManager(() => now);
            int received = 0;
            using var sub = hostChannels.Register("burst.test", (_, __) => received++);

            var network = new FakeNetworkHarness();
            using (var host = new ConnectionManager(network.CreateHost(1)))
            {
                host.HostSession("Host", 7992);
                host.Session.AddPlayer(2, "Spammer");
                host.Session.AddPlayer(3, "Honest");
                hostChannels.BindSession(host.Session, host);

                Assert.IsTrue(ModChannelManager.TrySerializeFrame(host.Session.SessionId, "burst.test", new byte[] { 42 }, out byte[] frame));

                // Peer 2 sends 100 messages within 0s -> only 64 accepted
                for (int i = 0; i < 100; i++)
                    hostChannels.HandlePacketRaw(2, frame);
                Assert.AreEqual(ModChannelManager.MaxMessagesPerWindowPerPeer, received);

                // Peer 3 has an independent budget -> accepted immediately
                hostChannels.HandlePacketRaw(3, frame);
                Assert.AreEqual(ModChannelManager.MaxMessagesPerWindowPerPeer + 1, received);

                // Advance clock past 1s sliding window -> peer 2 admitted again
                now += 1.05;
                hostChannels.HandlePacketRaw(2, frame);
                Assert.AreEqual(ModChannelManager.MaxMessagesPerWindowPerPeer + 2, received);
            }
        }

        // ── Pillar 3: Handshake Compatibility Tags ──────────────────────────

        [Test]
        public void HandshakeRegistry_IsOrderIndependent_BoundedTo128Bytes_AndReversible()
        {
            var moduleId = new Guid("11111111-2222-3333-4444-555555555555");
            Assert.AreEqual("", ModHandshakeRegistry.CurrentSuffix);
            string baseline = PluginMetadata.NetworkVersionFor("0.18.2.1T", moduleId);
            Assert.IsFalse(baseline.Contains("+M/"));

            int changeCount = 0;
            Action onChanged = () => changeCount++;
            ModHandshakeRegistry.Changed += onChanged;
            try
            {
                // Order A then B
                string digestAB;
                using (var a = TcampApi.RegisterCompatibilityTag("alpha.mod", "1.0.0"))
                using (var b = TcampApi.RegisterCompatibilityTag("beta.mod", "2.5"))
                {
                    digestAB = ModHandshakeRegistry.CurrentSuffix;
                    StringAssert.StartsWith("+M/", digestAB);
                    Assert.AreEqual(11, digestAB.Length);
                    Assert.IsTrue(PluginMetadata.NetworkVersionFor("0.18.2.1T", moduleId).EndsWith(digestAB, StringComparison.Ordinal));
                }

                // Cleared on Dispose
                Assert.AreEqual("", ModHandshakeRegistry.CurrentSuffix);
                Assert.AreEqual(baseline, PluginMetadata.NetworkVersionFor("0.18.2.1T", moduleId));

                // Order B then A must produce the exact same deterministic digest
                using (var b = TcampApi.RegisterCompatibilityTag("beta.mod", "2.5"))
                using (var a = TcampApi.RegisterCompatibilityTag("alpha.mod", "1.0.0"))
                {
                    Assert.AreEqual(digestAB, ModHandshakeRegistry.CurrentSuffix);

                    // Even with an absurdly long game version string, Steam's 128-byte limit holds
                    // and the +M/<8hex> suffix is always preserved intact.
                    string hugeGameVer = new string('x', 200);
                    string netVer = PluginMetadata.NetworkVersionFor(hugeGameVer, moduleId);
                    Assert.LessOrEqual(Encoding.UTF8.GetByteCount(netVer), ModHandshakeRegistry.MaxNetworkVersionBytes);
                    StringAssert.EndsWith(digestAB, netVer);
                    Assert.AreNotEqual(netVer, PluginMetadata.NetworkVersionFor(hugeGameVer, Guid.NewGuid()));
                }

                // Validation rejects invalid IDs/fingerprints
                Assert.Throws<ArgumentException>(() => TcampApi.RegisterCompatibilityTag("bad id", "1.0"));
                Assert.Throws<ArgumentException>(() => TcampApi.RegisterCompatibilityTag("ok.id", ""));
                Assert.Throws<ArgumentException>(() => TcampApi.RegisterCompatibilityTag("ok.id", "line\nbreak"));
                Assert.GreaterOrEqual(changeCount, 4);
            }
            finally
            {
                ModHandshakeRegistry.Changed -= onChanged;
            }
        }

        // ── Pillar 5: Spawn Lifecycle, Airfield Repair & Station Refill ─────

        [Test]
        public void SpawnLifecycleEvents_IsolateThrowingSubscribers()
        {
            var seenBefore = new List<TcampAircraftSpawnContext>();
            var seenAfter = new List<TcampAircraftSpawnContext>();

            TcampApi.OnBeforePlayerAircraftSpawn += _ => throw new Exception("before-boom");
            TcampApi.OnBeforePlayerAircraftSpawn += ctx => seenBefore.Add(ctx);
            TcampApi.OnAfterPlayerAircraftSpawn += (_, __) => throw new Exception("after-boom");
            TcampApi.OnAfterPlayerAircraftSpawn += (ctx, _) => seenAfter.Add(ctx);

            var ctx = new TcampAircraftSpawnContext(2, "F-16C", isLocal: false, isSameLifeRebuild: true, lifeId: 4);
            TcampApi.NotifyBeforePlayerAircraftSpawn(ctx);
            TcampApi.NotifyAfterPlayerAircraftSpawn(ctx, null);

            Assert.AreEqual(1, seenBefore.Count);
            Assert.AreEqual(1, seenAfter.Count);
            Assert.AreEqual(2UL, seenBefore[0].PeerId);
            Assert.AreEqual("F-16C", seenBefore[0].AircraftType);
            Assert.IsFalse(seenBefore[0].IsLocal);
            Assert.IsTrue(seenBefore[0].IsSameLifeRebuild);
            Assert.AreEqual(4u, seenBefore[0].LifeId);
        }

        [Test]
        public void ValidateAirfieldRepair_EnforcesScopeLifeMotionAirfieldNeedsRepairAndCooldown()
        {
            var scope = new WorldScope(77, 3);
            var player = new PlayerInfo
            {
                PeerId = 2,
                PlayerName = "Pilot",
                LifeId = 5,
                LoadoutEpoch = 2,
                IsAlive = true,
                IsAwaitingRespawn = false,
                SelectedAircraft = "AV8B"
            };

            WorldRecord MakeRecord(Func<AircraftStatePacket, AircraftStatePacket> mutateMotion = null, uint life = 5, uint epoch = 2, bool alive = true)
            {
                var motion = new AircraftStatePacket
                {
                    PlayerId = 2,
                    AircraftType = "AV8B",
                    RotW = 1,
                    IsWeightOnWheels = true,
                    VelX = 0.2f,
                    VelY = 0f,
                    VelZ = 0f,
                    Throttle = 0.01f
                };
                if (mutateMotion != null) motion = mutateMotion(motion);
                var world = new ReplicatedWorld(true, scope);
                return world.Create(WorldObjectKind.Aircraft, 2, life, "AV8B", new WorldActorState
                {
                    Motion = motion,
                    Alive = alive,
                    LoadoutEpoch = epoch,
                    Loadout = "Dogfight"
                }.Serialize());
            }

            WorldInput MakeInput(byte[] payload = null, uint life = 5, uint epoch = 2, WorldScope? s = null) => new WorldInput
            {
                Scope = s ?? scope,
                Life = life,
                LoadoutEpoch = epoch,
                Kind = WorldInputKind.AirfieldRepair,
                Sequence = 1,
                HostTime = 50.0,
                Payload = payload ?? new byte[] { 1 }
            };

            // Valid parked damaged / low-fuel aircraft at airfield with no prior repair -> None
            Assert.AreEqual(WorldInputRejection.None,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: double.NaN, out _));

            // Empty payload also valid (host-side damage repair)
            Assert.AreEqual(WorldInputRejection.None,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(Array.Empty<byte>()), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: 40.0, out _));

            // Cooldown (< 3s since last repair) -> NotReady
            Assert.AreEqual(WorldInputRejection.NotReady,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: 48.0, out _));

            // Stale scope / life -> Life
            Assert.AreEqual(WorldInputRejection.Life,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(s: new WorldScope(77, 4)), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: double.NaN, out _));
            Assert.AreEqual(WorldInputRejection.Life,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(life: 4), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: double.NaN, out _));

            // Stale loadout epoch -> Loadout
            Assert.AreEqual(WorldInputRejection.Loadout,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(epoch: 1), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: double.NaN, out _));

            // Airborne -> Invalid
            Assert.AreEqual(WorldInputRejection.Invalid,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(m => { m.IsWeightOnWheels = false; return m; }), MakeInput(), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: double.NaN, out _));

            // Moving too fast (speed >= 1 m/s) -> Invalid
            Assert.AreEqual(WorldInputRejection.Invalid,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(m => { m.VelX = 1.5f; return m; }), MakeInput(), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: double.NaN, out _));

            // Throttle >= 0.05 (using value above 8-bit quantization threshold) -> Invalid
            Assert.AreEqual(WorldInputRejection.Invalid,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(m => { m.Throttle = 0.1f; return m; }), MakeInput(), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: double.NaN, out _));

            // NaN clock while cooldown exists -> NotReady
            Assert.AreEqual(WorldInputRejection.NotReady,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(), "AV8B",
                    atAirfield: true, needsRepair: true, now: double.NaN, lastRepairAt: 40.0, out _));

            // Off airfield -> Invalid
            Assert.AreEqual(WorldInputRejection.Invalid,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(), "AV8B",
                    atAirfield: false, needsRepair: true, now: 50.0, lastRepairAt: double.NaN, out _));

            // Pristine full-fuel aircraft (needsRepair == false) -> Invalid
            Assert.AreEqual(WorldInputRejection.Invalid,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(), "AV8B",
                    atAirfield: true, needsRepair: false, now: 50.0, lastRepairAt: double.NaN, out _));

            // Malformed payload -> Invalid
            Assert.AreEqual(WorldInputRejection.Invalid,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(new byte[] { 1, 2 }), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: double.NaN, out _));
            Assert.AreEqual(WorldInputRejection.Invalid,
                NativeWorldReplication.ValidateAirfieldRepair(scope, 2, player, MakeRecord(), MakeInput(new byte[] { 2 }), "AV8B",
                    atAirfield: true, needsRepair: true, now: 50.0, lastRepairAt: double.NaN, out _));
        }

        [Test]
        public void WorldInputGate_And_ChannelAcknowledge_SupportAirfieldRepairEndToEnd()
        {
            var network = new FakeNetworkHarness(new PacketChaosSettings { MinimumLatencySeconds = 0.01, MaximumLatencySeconds = 0.01 });
            using (var host = new ConnectionManager(network.CreateHost(1)))
            using (var client = new ConnectionManager(network.CreateClient(2)))
            {
                host.HostSession("Host", 7993);
                client.JoinSession("fake", 7993);
                Action tick = () => { network.AdvanceFrame(0.02); host.Update(0.02f); client.Update(0.02f); };
                for (int i = 0; i < 20; i++) tick();

                client.TryCompleteLobbyWelcome(1, 2, host.Session.SessionId);
                client.Session.LocalPeerId = 2;
                var hostP2 = host.Session.AddPlayer(2, "Client");
                var clientP2 = client.Session.AddPlayer(2, "Client");
                foreach (var p in new[] { hostP2, clientP2 })
                {
                    p.LifeId = 3;
                    p.LoadoutEpoch = 2;
                    p.IsAlive = true;
                    p.IsAwaitingRespawn = false;
                }
                foreach (var session in new[] { host.Session, client.Session })
                {
                    session.MatchId = 1;
                    foreach (var state in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                        session.StateMachine.TryTransition(state);
                }

                var scope = new WorldScope(host.Session.SessionId, 1);
                using (var server = new WorldInputChannel(host.Session, host, scope, () => network.Clock.TimeSeconds + 200))
                using (var owner = new WorldInputChannel(client.Session, client, scope, () => network.Clock.TimeSeconds + 10))
                {
                    var accepted = new List<WorldInputResult>();
                    var rejected = new List<WorldInputResult>();
                    owner.Accepted += r => accepted.Add(r);
                    owner.Rejected += r => rejected.Add(r);
                    server.Command += (peer, input) =>
                    {
                        if (input.Kind == WorldInputKind.AirfieldRepair)
                            server.Acknowledge(peer, input);
                    };

                    // Pump clock sync
                    for (int i = 0; i < 30; i++) { tick(); server.Update(); owner.Update(); }
                    Assert.IsTrue(owner.HasClock);

                    uint seq = owner.Submit(WorldInputKind.AirfieldRepair, new byte[] { 1 });
                    Assert.AreNotEqual(0u, seq);

                    for (int i = 0; i < 20; i++) { tick(); server.Update(); owner.Update(); }
                    Assert.AreEqual(1, accepted.Count);
                    Assert.AreEqual(0, rejected.Count);
                    Assert.AreEqual(WorldInputKind.AirfieldRepair, accepted[0].Kind);
                    Assert.AreEqual(seq, accepted[0].Sequence);
                    Assert.AreEqual(WorldInputRejection.None, accepted[0].Reason);

                    // A delayed approval must never refuel another loadout on this same life.
                    Assert.AreNotEqual(0u, owner.Submit(WorldInputKind.AirfieldRepair, new byte[] { 1 }));
                    clientP2.LoadoutEpoch++;
                    for (int i = 0; i < 20; i++) { tick(); server.Update(); owner.Update(); }
                    Assert.AreEqual(2, server.AcceptedInputs);
                    Assert.AreEqual(1, accepted.Count);
                }
            }
        }

        [Test]
        public void SimultaneousReloadsShareTheLastReserveAndKeepItThroughRecoveryAndBeltChanges()
        {
            var actor = new WorldActorState
            {
                Motion = new AircraftStatePacket { PlayerId = 2, RotW = 1 }, Alive = true,
                Loadout = "Test", LoadoutEpoch = 4, StoreReserves = new Dictionary<string, int> { ["shared"] = 3 },
                Stores = new[] { new WorldStoreSlot { Station = 1, Type = "shared" }, new WorldStoreSlot { Station = 2, Type = "shared" } }
            };
            var first = actor.ShallowClone();
            int a = 2, b = 2;
            Assert.IsTrue(NativeWorldReplication.TrySpendStoreReserve(first, "shared", 0, ref a));
            Assert.AreEqual(2, a);
            Assert.AreEqual(3, actor.StoreReserves["shared"], "The previous world record must stay immutable");
            Assert.IsFalse(first.HasSameAuthoritativeMetadata(actor));
            var recovered = WorldActorState.Deserialize(first.Serialize());
            Assert.IsTrue(first.HasSameAuthoritativeMetadata(recovered));
            Assert.IsTrue(NativeWorldReplication.TrySpendStoreReserve(recovered, "shared", 0, ref b));
            Assert.AreEqual(1, b);
            var exhausted = WorldActorState.Deserialize(recovered.Serialize());
            Assert.IsFalse(NativeWorldReplication.TrySpendStoreReserve(exhausted, "shared", 0, ref b));
            var player = new PlayerInfo { LoadoutEpoch = 4 };
            NativeWorldReplication.ApplyAcceptedRearmSelection(player, "Plane", exhausted,
                new AmmoBeltRearmRequest { Loadout = "Test", BeltOnly = true });
            Assert.AreEqual(0, exhausted.StoreReserves["shared"]);
            NativeWorldReplication.ApplyAcceptedRearmSelection(player, "Plane", exhausted,
                new AmmoBeltRearmRequest { Loadout = "Test" });
            Assert.IsNull(exhausted.StoreReserves);
        }

        [Test]
        public void CallbackFreeRepairStillMatchesOnlyItsOwnLiveRequest()
        {
            var scope = new WorldScope(10, 2);
            var player = new PlayerInfo { LifeId = 4, LoadoutEpoch = 5, IsAlive = true };
            var pending = new NativeWorldReplication.AirfieldRepairRequest
                { Scope = scope, Life = 4, Epoch = 5, Deadline = 8 };
            var response = new WorldInputResult { Scope = scope, Life = 4, LoadoutEpoch = 5, Sequence = 6,
                Kind = WorldInputKind.AirfieldRepair };
            Assert.IsTrue(pending.Matches(response, true));
            Assert.IsFalse(pending.Matches(response, false));
            pending.Sequence = 6;
            Assert.IsTrue(pending.Matches(response, false));
            Assert.IsTrue(pending.IsCurrent(scope, player, 7));
            Assert.IsFalse(pending.IsCurrent(scope, player, 9));
            Assert.IsFalse(pending.IsCurrent(new WorldScope(10, 3), player, 7));
            response.Sequence--;
            Assert.IsFalse(pending.Matches(response, false));
            response.Sequence++;
            response.LoadoutEpoch++;
            Assert.IsFalse(pending.Matches(response, false));
            player.LoadoutEpoch++;
            Assert.IsFalse(pending.IsCurrent(scope, player, 7));
            player.LoadoutEpoch--;
            player.IsAlive = false;
            Assert.IsFalse(pending.IsCurrent(scope, player, 7));
            player.IsAlive = true;
            player.LifeId++;
            Assert.IsFalse(pending.IsCurrent(scope, player, 7));
        }

        [Test]
        public void RequestAirfieldRepair_And_HostRefillStation_FailGracefullyWhenWorldInactive()
        {
            bool callbackCalled = false;
            bool okResult = true;
            string reason = null;
            Assert.IsFalse(TcampApi.RequestAirfieldRepair((ok, msg) =>
            {
                callbackCalled = true;
                okResult = ok;
                reason = msg;
            }));
            Assert.IsTrue(callbackCalled);
            Assert.IsFalse(okResult);
            Assert.IsNotEmpty(reason);

            Assert.AreEqual(TcampRequestResult.NoSession, TcampApi.HostRefillStation(default, 1, 2));
        }

        // ── Pillar 6: Lobby UI Extension Point ──────────────────────────────

        [Test]
        public void LobbyRegistry_OrdersDeterministically_AndUnregistersOnDispose()
        {
            int changes = 0;
            Action onChange = () => changes++;
            ModLobbyRegistry.Changed += onChange;
            try
            {
                Assert.Throws<ArgumentNullException>(() => TcampApi.RegisterLobbyAircraftAction(null));
                Assert.Throws<ArgumentException>(() => TcampApi.RegisterLobbyAircraftAction(new TcampLobbyAction
                {
                    Id = "",
                    Label = "X",
                    OnClick = (_, __) => { }
                }));
                Assert.Throws<ArgumentException>(() => TcampApi.RegisterLobbyAircraftAction(new TcampLobbyAction
                {
                    Id = "no.click",
                    Label = "X",
                    OnClick = null
                }));

                using var b = TcampApi.RegisterLobbyAircraftAction(new TcampLobbyAction
                {
                    Id = "mod.b",
                    Label = "B",
                    Order = 20,
                    OnClick = (_, __) => { }
                });
                using var a = TcampApi.RegisterLobbyAircraftAction(new TcampLobbyAction
                {
                    Id = "mod.a",
                    Label = "A",
                    Order = 10,
                    OnClick = (_, __) => { }
                });
                using var a2 = TcampApi.RegisterLobbyAircraftAction(new TcampLobbyAction
                {
                    Id = "mod.a2",
                    Label = "A2",
                    Order = 10,
                    OnClick = (_, __) => { }
                });

                var snap = ModLobbyRegistry.GetSnapshot();
                Assert.AreEqual(3, snap.Length);
                Assert.AreEqual("mod.a", snap[0].Id);
                Assert.AreEqual("mod.a2", snap[1].Id);
                Assert.AreEqual("mod.b", snap[2].Id);

                a.Dispose();
                a.Dispose(); // idempotent dispose
                snap = ModLobbyRegistry.GetSnapshot();
                Assert.AreEqual(2, snap.Length);
                Assert.AreEqual("mod.a2", snap[0].Id);
                Assert.AreEqual("mod.b", snap[1].Id);
                Assert.GreaterOrEqual(changes, 4);
            }
            finally
            {
                ModLobbyRegistry.Changed -= onChange;
            }
        }

        [Test]
        public void LobbySettingRegistry_OrdersDeterministically_ValidatesAndUnregisters()
        {
            int changes = 0;
            Action onChange = () => changes++;
            ModLobbyRegistry.Changed += onChange;
            try
            {
                Assert.Throws<ArgumentNullException>(() => TcampApi.RegisterLobbySettingAction(null));
                Assert.Throws<ArgumentException>(() => TcampApi.RegisterLobbySettingAction(new TcampLobbySettingAction
                {
                    Id = "",
                    Label = "X",
                    OnHostClick = _ => { }
                }));
                Assert.Throws<ArgumentException>(() => TcampApi.RegisterLobbySettingAction(new TcampLobbySettingAction
                {
                    Id = "no.click",
                    Label = "X",
                    OnHostClick = null
                }));

                using var s2 = TcampApi.RegisterLobbySettingAction(new TcampLobbySettingAction
                {
                    Id = "rule.z",
                    Label = "Z:",
                    Order = 20,
                    GetValueText = () => "ON",
                    OnHostClick = _ => { }
                });
                using var s1 = TcampApi.RegisterLobbySettingAction(new TcampLobbySettingAction
                {
                    Id = "rule.a",
                    Label = "A:",
                    Order = 5,
                    GetValueText = () => "OFF",
                    OnHostClick = _ => { }
                });

                var snap = ModLobbyRegistry.GetSettingSnapshot();
                Assert.AreEqual(2, snap.Length);
                Assert.AreEqual("rule.a", snap[0].Id);
                Assert.AreEqual("rule.z", snap[1].Id);

                int beforeRefresh = changes;
                TcampApi.RefreshLobbyUi();
                Assert.AreEqual(beforeRefresh + 1, changes);

                s1.Dispose();
                snap = ModLobbyRegistry.GetSettingSnapshot();
                Assert.AreEqual(1, snap.Length);
                Assert.AreEqual("rule.z", snap[0].Id);
            }
            finally
            {
                ModLobbyRegistry.Changed -= onChange;
            }
        }

        // ── Expanded Pillar 1: Match, Team, Phase & Score Snapshots ─────────

        [Test]
        public void MatchSnapshot_Teams_PhaseEvents_AndScoreboardEvents_WorkEndToEnd()
        {
            var phases = new List<(TcampPhase Old, TcampPhase New)>();
            var kills = new List<TcampKillEvent>();
            var points = new List<TcampPointsEvent>();
            var campaignKills = new List<TcampCampaignKillEvent>();
            int scoresChanged = 0;

            TcampApi.OnPhaseChanged += (_, __) => throw new Exception("phase-boom");
            TcampApi.OnPhaseChanged += (o, n) => phases.Add((o, n));
            TcampApi.OnPlayerKillOrDeath += _ => throw new Exception("kill-boom");
            TcampApi.OnPlayerKillOrDeath += k => kills.Add(k);
            TcampApi.OnPointsAwarded += p => points.Add(p);
            TcampApi.OnCampaignEntityKilled += c => campaignKills.Add(c);
            TcampApi.OnScoresChanged += () => scoresChanged++;

            var network = new FakeNetworkHarness();
            using (var hostConn = new ConnectionManager(network.CreateHost(1)))
            {
                hostConn.HostSession("AceHost", 7994);
                var session = hostConn.Session;
                session.GameMode = Core.MultiplayerGameMode.TeamDogfight;
                session.MapName = "ActionIsland2";
                session.TeamCount = 2;

                var p1 = session.GetPlayer(1);
                p1.Team = Core.MultiplayerTeam.Team1;
                p1.SelectedAirfield = "NorthBase";
                p1.IsReady = true;

                var p2 = session.AddPlayer(2, "Wingman");
                p2.Team = Core.MultiplayerTeam.Team1;
                var p3 = session.AddPlayer(3, "Bandit");
                p3.Team = Core.MultiplayerTeam.Team2;

                using (var scores = new Game.ScoreTracker(session, hostConn.Router, () => 10f, hostConn))
                {
                    TcampApi.BindSession(session, hostConn, null, null, null, scores);

                    Assert.AreEqual(TcampGameMode.TeamDogfight, TcampApi.GameMode);
                    Assert.AreEqual("ActionIsland2", TcampApi.MapName);
                    Assert.AreEqual(2, TcampApi.TeamCount);
                    Assert.IsTrue(TcampApi.TryGetMatchInfo(out var match));
                    Assert.AreEqual(session.SessionId, match.SessionId);
                    Assert.AreEqual("AceHost", match.HostName);
                    Assert.AreEqual(3, match.PlayerCount);
                    Assert.AreEqual(TcampGameMode.TeamDogfight, match.GameMode);

                    Assert.IsTrue(TcampApi.ArePlayersFriendly(1, 1));
                    Assert.IsTrue(TcampApi.ArePlayersFriendly(1, 2));
                    Assert.IsFalse(TcampApi.ArePlayersFriendly(1, 3));

                    // State transitions raise OnPhaseChanged cleanly
                    Assert.IsTrue(session.StateMachine.TryTransition(GameState.Loading));
                    Assert.IsTrue(session.StateMachine.TryTransition(GameState.Spawning));
                    Assert.IsTrue(session.StateMachine.TryTransition(GameState.InGame));
                    Assert.Contains((TcampPhase.Lobby, TcampPhase.Loading), phases);
                    Assert.Contains((TcampPhase.Loading, TcampPhase.Spawning), phases);
                    Assert.Contains((TcampPhase.Spawning, TcampPhase.InGame), phases);

                    // Record a player kill -> fires OnPlayerKillOrDeath + updates snapshot & team totals
                    scores.RecordKill(1, 3, "AIM-9L");
                    Assert.AreEqual(1, kills.Count);
                    Assert.AreEqual(1UL, kills[0].KillerPeerId);
                    Assert.AreEqual(3UL, kills[0].VictimPeerId);
                    Assert.AreEqual("AIM-9L", kills[0].WeaponName);
                    Assert.IsFalse(kills[0].IsFriendlyFire);
                    Assert.IsFalse(kills[0].IsSelfOrEnvironment);
                    Assert.AreEqual(1, TcampApi.GetTeamKills(1));
                    Assert.Greater(TcampApi.GetTeamPoints(1), 0);

                    // HostAwardPoints updates canonical points & emits OnPointsAwarded
                    int pointsBeforeBonus = points.Count;
                    Assert.IsTrue(TcampApi.HostAwardPoints(2, 250, "Zone Captured"));
                    Assert.IsFalse(TcampApi.HostAwardPoints(2, 0, "Zero"));
                    Assert.AreEqual(pointsBeforeBonus + 1, points.Count);
                    var bonusEvt = points[points.Count - 1];
                    Assert.AreEqual(2UL, bonusEvt.PeerId);
                    Assert.AreEqual(250, bonusEvt.PointsDelta);
                    Assert.AreEqual("Zone Captured", bonusEvt.Label);

                    Assert.IsTrue(TcampApi.TryGetPlayer(1, out var snap1));
                    Assert.AreEqual(1, snap1.TeamId);
                    Assert.AreEqual(1, snap1.Kills);
                    Assert.AreEqual("NorthBase", snap1.SelectedAirfield);
                    Assert.IsTrue(snap1.IsReady);

                    Assert.IsTrue(TcampApi.TryGetPlayer(2, out var snap2));
                    Assert.AreEqual(250, snap2.Points);

                    // Campaign AI kill event
                    Assert.IsTrue(scores.RecordCampaignEntityKill(1, 42, "MiG-21", "M61", 1));
                    Assert.AreEqual(1, campaignKills.Count);
                    Assert.AreEqual(42u, campaignKills[0].EntityId);
                    Assert.AreEqual("MiG-21", campaignKills[0].VictimName);
                    Assert.GreaterOrEqual(scoresChanged, 3);

                    TcampApi.UnbindSession();
                    Assert.AreEqual((TcampPhase.InGame, TcampPhase.Disconnected), phases[phases.Count - 1]);
                }
            }
        }

        // ── Expanded Pillar 2: Auto-Synced Player & Match Properties ────────

        [Test]
        public void ModPropertyStore_SyncsPlayerAndMatchProperties_LateJoiners_Cleanup_AndSecurity()
        {
            double now = 100.0;
            var hostStore = new ModPropertyStore(() => now);
            var client2Store = new ModPropertyStore(() => now);
            var client3Store = new ModPropertyStore(() => now);

            var hostPlayerEvents = new List<(ulong Peer, string Key, string Val)>();
            var client2PlayerEvents = new List<(ulong Peer, string Key, string Val)>();
            var client2MatchEvents = new List<(string Key, string Val)>();

            hostStore.PlayerPropertyChanged += (p, k, v) => hostPlayerEvents.Add((p, k, v));
            client2Store.PlayerPropertyChanged += (p, k, v) => client2PlayerEvents.Add((p, k, v));
            client2Store.MatchPropertyChanged += (k, v) => client2MatchEvents.Add((k, v));

            var network = new FakeNetworkHarness(new PacketChaosSettings { MinimumLatencySeconds = 0.01, MaximumLatencySeconds = 0.01 });
            using (var host = new ConnectionManager(network.CreateHost(1)))
            using (var client2 = new ConnectionManager(network.CreateClient(2)))
            using (var client3 = new ConnectionManager(network.CreateClient(3)))
            {
                host.HostSession("Host", 7995);
                client2.JoinSession("fake", 7995);
                Action pump = () =>
                {
                    for (int i = 0; i < 15; i++)
                    {
                        network.AdvanceFrame(0.02);
                        host.Update(0.02f);
                        client2.Update(0.02f);
                        client3.Update(0.02f);
                    }
                };
                pump();
                client2.TryCompleteLobbyWelcome(1, 2, host.Session.SessionId);
                client2.Session.LocalPeerId = 2;
                client2.Session.AddPlayer(1, "Host");
                client2.Session.AddPlayer(2, "Client2");
                host.Session.AddPlayer(2, "Client2");

                hostStore.BindSession(host.Session, host);
                client2Store.BindSession(client2.Session, client2);

                // Host sets match property & own player property -> synced to Client2
                Assert.IsTrue(hostStore.HostSetMatchProperty("arcade.mode", "enabled"));
                byte[] earlySnapshot = hostStore.SerializeSnapshotLocked(host.Session.SessionId);
                Assert.IsTrue(hostStore.SetLocalPlayerProperty("skin.f16", "TigerMeet"));
                // Client cannot set match property
                Assert.IsFalse(client2Store.HostSetMatchProperty("arcade.mode", "hacked"));
                // Client sets its own player property -> validated by Host & echoed to everyone
                Assert.IsTrue(client2Store.SetLocalPlayerProperty("skin.f16", "Aggressor"));

                pump();

                Assert.IsTrue(client2Store.TryGetMatchProperty("arcade.mode", out string modeVal));
                Assert.AreEqual("enabled", modeVal);
                Assert.IsTrue(client2Store.TryGetPlayerProperty(1, "skin.f16", out string hostSkin));
                Assert.AreEqual("TigerMeet", hostSkin);
                Assert.IsTrue(hostStore.TryGetPlayerProperty(2, "skin.f16", out string c2SkinOnHost));
                Assert.AreEqual("Aggressor", c2SkinOnHost);
                Assert.IsTrue(client2Store.TryGetPlayerProperty(2, "skin.f16", out string c2SkinSelf));
                Assert.AreEqual("Aggressor", c2SkinSelf);

                // Anti-spoofing: Client2 sending a crafted packet targeting peerId=1 must be keyed to sender=2!
                byte[] spoofedPlayer = ModPropertyStore.SerializeSetPlayer(host.Session.SessionId, 1, "skin.f16", "SpoofedHost", 2);
                hostStore.HandlePacketRaw(2, spoofedPlayer);
                Assert.IsTrue(hostStore.TryGetPlayerProperty(1, "skin.f16", out hostSkin));
                Assert.AreEqual("TigerMeet", hostSkin, "Client must never overwrite Host properties");
                Assert.IsTrue(hostStore.TryGetPlayerProperty(2, "skin.f16", out c2SkinOnHost));
                Assert.AreEqual("SpoofedHost", c2SkinOnHost);

                // Client sending OpSetMatch is rejected by Host
                byte[] spoofedMatch = ModPropertyStore.SerializeSetMatch(host.Session.SessionId, "arcade.mode", "hacked", 1);
                hostStore.HandlePacketRaw(2, spoofedMatch);
                Assert.IsTrue(hostStore.TryGetMatchProperty("arcade.mode", out modeVal));
                Assert.AreEqual("enabled", modeVal);

                // Late joiner (Peer 3) connects and joins -> automatically receives full snapshot
                client3.JoinSession("fake", 7995);
                pump();
                client3.TryCompleteLobbyWelcome(1, 3, host.Session.SessionId);
                client3.Session.LocalPeerId = 3;
                client3.Session.AddPlayer(1, "Host");
                client3.Session.AddPlayer(2, "Client2");
                client3.Session.AddPlayer(3, "Client3");
                client3Store.BindSession(client3.Session, client3);
                host.Session.AddPlayer(3, "Client3");
                pump();

                Assert.IsTrue(client3Store.TryGetMatchProperty("arcade.mode", out string lateMatchVal));
                Assert.AreEqual("enabled", lateMatchVal);
                Assert.IsTrue(client3Store.TryGetPlayerProperty(1, "skin.f16", out string lateP1Skin));
                Assert.AreEqual("TigerMeet", lateP1Skin);
                Assert.IsTrue(client3Store.TryGetPlayerProperty(2, "skin.f16", out string lateP2Skin));
                Assert.AreEqual("SpoofedHost", lateP2Skin);

                // Deletion via null removes key and notifies subscribers
                Assert.IsTrue(hostStore.HostSetMatchProperty("arcade.mode", null));
                pump();
                Assert.IsFalse(client2Store.TryGetMatchProperty("arcade.mode", out _));
                Assert.Contains(("arcade.mode", (string)null), client2MatchEvents);
                client2Store.HandlePacketRaw(1, earlySnapshot);
                Assert.IsFalse(client2Store.TryGetMatchProperty("arcade.mode", out _),
                    "A delayed snapshot must not resurrect deleted settings");

                // Player disconnect automatically clears that peer's properties
                host.Session.RemovePlayer(2);
                Assert.IsFalse(hostStore.TryGetPlayerProperty(2, "skin.f16", out _));
                Assert.Contains((2UL, "skin.f16", (string)null), hostPlayerEvents);
                pump();
                Assert.IsFalse(client3Store.TryGetPlayerProperty(2, "skin.f16", out _));

                // Key/value validation bounds
                Assert.IsFalse(hostStore.HostSetMatchProperty("bad key", "v"));
                Assert.IsFalse(hostStore.HostSetMatchProperty(new string('k', ModPropertyStore.MaxKeyBytes + 1), "v"));
                Assert.IsFalse(hostStore.HostSetMatchProperty("valid.key", new string('v', ModPropertyStore.MaxValueBytes + 1)));
            }
        }

        [Test]
        public void ModPropertyStore_RepairsGapsAndRejectsStaleWritesEvenAfterDeletion()
        {
            double now = 10;
            var hostStore = new ModPropertyStore(() => now);
            var clientStore = new ModPropertyStore(() => now);
            var network = new FakeNetworkHarness();
            using (var host = new ConnectionManager(network.CreateHost(1)))
            using (var client = new ConnectionManager(network.CreateClient(2)))
            {
                host.HostSession("Host", 7997);
                client.JoinSession("fake", 7997);
                void Pump()
                {
                    for (int i = 0; i < 20; i++)
                    {
                        network.AdvanceFrame(0.02);
                        host.Update(0.02f);
                        client.Update(0.02f);
                    }
                }
                Pump();
                ulong sid = host.Session.SessionId;
                client.TryCompleteLobbyWelcome(1, 2, sid);
                client.Session.LocalPeerId = 2;
                host.Session.AddPlayer(2, "Client");
                hostStore.BindSession(host.Session, host);
                clientStore.BindSession(client.Session, client);
                Pump();

                hostStore.HandlePacketRaw(2, ModPropertyStore.SerializeSetPlayer(sid, 2, "color", null, 3));
                hostStore.HandlePacketRaw(2, ModPropertyStore.SerializeSetPlayer(sid, 2, "color", "red", 1));
                hostStore.HandlePacketRaw(2, ModPropertyStore.SerializeSetPlayer(sid, 2, "other", "blue", 2));
                Assert.IsFalse(hostStore.TryGetPlayerProperty(2, "color", out _));
                Assert.IsTrue(hostStore.TryGetPlayerProperty(2, "other", out _));
                byte[] old = hostStore.SerializeSnapshotLocked(sid);
                hostStore.HostSetMatchProperty("mode", "current");
                hostStore.HostSetMatchProperty("mode", null);
                hostStore.HandlePacketRaw(2, ModPropertyStore.SerializeSetPlayer(sid, 2, "other", null, 4));
                // Deliver update 4 before 1..3. The snapshot prior to the gap cannot fill it.
                clientStore.HandlePacketRaw(1, ModPropertyStore.SerializeSetPlayer(sid, 2, "other", null, 4));
                clientStore.HandlePacketRaw(1, old);
                Assert.IsFalse(clientStore.TryGetPlayerProperty(2, "other", out _));
                now += 2;
                clientStore.Tick();
                Pump();
                clientStore.HandlePacketRaw(1, ModPropertyStore.SerializeSetMatch(sid, "mode", "current", 2));
                Assert.IsFalse(clientStore.TryGetMatchProperty("mode", out _));
                Assert.IsFalse(clientStore.TryGetPlayerProperty(2, "other", out _));
            }
        }

        [Test]
        public void ModPropertyStore_EnforcesPerPeerKeyCapAndRateLimit()
        {
            double now = 50.0;
            var hostStore = new ModPropertyStore(() => now);
            var network = new FakeNetworkHarness();
            using (var host = new ConnectionManager(network.CreateHost(1)))
            {
                host.HostSession("Host", 7996);
                host.Session.AddPlayer(2, "Spammer");
                hostStore.BindSession(host.Session, host);

                // Peer 2 sends 40 updates inside 0s -> rate-limited at 32 updates/sec
                for (int i = 0; i < 40; i++)
                {
                    byte[] pkt = ModPropertyStore.SerializeSetPlayer(host.Session.SessionId, 2, "k" + i, "v", (ulong)i + 1);
                    hostStore.HandlePacketRaw(2, pkt);
                }
                var p2Props = new Dictionary<string, string>();
                hostStore.GetPlayerProperties(2, p2Props);
                Assert.AreEqual(ModPropertyStore.MaxUpdatesPerWindowPerPeer, p2Props.Count);

                // Advance clock past rate window -> still blocked by MaxKeysPerPeer (32) for new keys
                now += 1.5;
                byte[] extraKeyPkt = ModPropertyStore.SerializeSetPlayer(host.Session.SessionId, 2, "overflow.key", "v", 41);
                hostStore.HandlePacketRaw(2, extraKeyPkt);
                Assert.IsFalse(hostStore.TryGetPlayerProperty(2, "overflow.key", out _));

                // Updating an existing key after window succeeds
                byte[] updateExisting = ModPropertyStore.SerializeSetPlayer(host.Session.SessionId, 2, "k0", "updated", 42);
                hostStore.HandlePacketRaw(2, updateExisting);
                Assert.IsTrue(hostStore.TryGetPlayerProperty(2, "k0", out string updated));
                Assert.AreEqual("updated", updated);
            }
        }

        // ── Expanded Pillars 4, 5 & 6: Coordinates, Despawn & Host Guards ───

        [Test]
        public void DespawnEvent_CoordinateFallback_HudValidation_AndHostToolsGuardCleanly()
        {
            var despawns = new List<TcampAircraftSpawnContext>();
            TcampApi.OnPlayerAircraftDespawning += (_, __) => throw new Exception("despawn-boom");
            TcampApi.OnPlayerAircraftDespawning += (ctx, _) => despawns.Add(ctx);

            var ctx = new TcampAircraftSpawnContext(2, "AV8B", isLocal: false, isSameLifeRebuild: false, lifeId: 9);
            TcampApi.NotifyPlayerAircraftDespawning(ctx, null);
            Assert.AreEqual(1, despawns.Count);
            Assert.AreEqual(2UL, despawns[0].PeerId);
            Assert.AreEqual(9u, despawns[0].LifeId);

            // Coordinate helpers fall back cleanly when outside an active session
            var pt = new UnityEngine.Vector3(12.5f, 450f, -88.25f);
            Assert.IsTrue(TcampApi.LocalToWorldPosition(pt, out double wx, out double wy, out double wz));
            Assert.IsTrue(TcampApi.WorldToLocalPosition(wx, wy, wz, out var back));
            Assert.AreEqual(pt.x, back.x, 1e-4f);
            Assert.AreEqual(pt.y, back.y, 1e-4f);
            Assert.AreEqual(pt.z, back.z, 1e-4f);

            // HUD message rejects empty input cleanly
            Assert.IsFalse(TcampApi.ShowHudMessage(null));
            Assert.IsFalse(TcampApi.ShowHudMessage("   "));

            // Host-only gameplay helpers fail cleanly when world inactive
            Assert.AreEqual(TcampRequestResult.NoSession, TcampApi.HostSetAmmo(default, gunAmmo: 500));
            Assert.AreEqual(TcampRequestResult.NoSession, TcampApi.HostRepairAircraft(default));
            Assert.AreEqual(TcampRequestResult.NoSession, TcampApi.HostApplyDamage(default, 50));
            Assert.IsFalse(TcampApi.HostAwardPoints(1, 100, "Bonus"));
            Assert.AreEqual(0.0, TcampApi.GetHostTime());
            Assert.AreEqual(0.0, TcampApi.RoundTripSeconds);
        }
    }
}
