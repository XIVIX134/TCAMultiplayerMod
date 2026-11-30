using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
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
    public class TerminalAircraftLifetimeTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static void Set(object owner, string field, object value)
            => owner.GetType().GetField(field, Private).SetValue(owner, value);

        private static object Get(object owner, string field)
            => owner.GetType().GetField(field, Private).GetValue(owner);

        private static object Invoke(object owner, string method, params object[] args)
            => owner.GetType().GetMethod(method, Private).Invoke(owner, args);

        private static void InitializeCollections(object owner, params string[] fields)
        {
            foreach (string field in fields)
                Set(owner, field, Activator.CreateInstance(owner.GetType().GetField(field, Private).FieldType));
        }

        private static WorldActorState ActorState(ulong peer, bool alive = true)
            => new WorldActorState { Motion = new AircraftStatePacket { PlayerId = peer, RotW = 1 },
                Alive = alive, LoadoutEpoch = 4, GunAmmo = 37, Flares = 11, Chaff = 6 };

        private static byte[] DamagePayload(ulong actor, bool destroyed)
            => new WorldDamageState { Actor = actor, Attacker = 99, AttackerPeer = 1, Weapon = "Gun",
                Parts = new[] { new WorldDamageState.Part { Key = "Hull#0", Hp = destroyed ? 0 : 630,
                    Destroyed = destroyed } } }.Serialize();

        private sealed class Scenario : IDisposable
        {
            internal readonly FakeNetworkHarness Network;
            internal readonly ConnectionManager[] Connections;
            internal readonly WorldSyncChannel[] Channels;
            internal readonly WorldInputChannel[] Inputs;
            internal readonly NativeWorldReplication[] Adapters;
            private readonly Action<WorldRecord>[] _changed;
            private readonly Action<ulong>[] _removed;
            internal bool DropDamage, DropActor;
            internal int InventoriesSent;
            internal GameSession Host => Connections[0].Session;
            internal GameSession Client => Connections[1].Session;
            internal ReplicatedWorld HostWorld => Channels[0].World;
            internal ReplicatedWorld ClientWorld => Channels[1].World;

            internal Scenario()
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("TerminalAircraftLifetime"));
                Network = new FakeNetworkHarness(new PacketChaosSettings { DecidePacket = packet => {
                    if (packet.SourcePeerId != 1 || packet.TargetPeerId != 2) return null;
                    // These small records fit one reliable frame; ACKs are left alone.
                    byte[] data = packet.Data;
                    if (data.Length > 5 && data[0] == 0xfe) data = data.Skip(5).ToArray();
                    if (data.Length > 0 && data[0] == (byte)PacketType.WorldInventory) InventoriesSent++;
                    var record = WorldCodec.ReadRecord(data);
                    bool shouldDrop = record != null
                        && ((DropDamage && record.Kind == WorldObjectKind.Damage)
                            || (DropActor && record.Kind == WorldObjectKind.Aircraft));
                    if (!shouldDrop)
                    {
                        var batch = WorldCodec.ReadBatch(data);
                        if (batch != null)
                        {
                            foreach (var entry in batch.Entries)
                            {
                                if (entry.Kind == WorldBatchEntryKind.FullRecord && entry.Record != null
                                    && ((DropDamage && entry.Record.Kind == WorldObjectKind.Damage)
                                        || (DropActor && entry.Record.Kind == WorldObjectKind.Aircraft)))
                                { shouldDrop = true; break; }
                                if (entry.Kind == WorldBatchEntryKind.AircraftDelta && DropActor)
                                { shouldDrop = true; break; }
                            }
                        }
                    }
                    return new PacketChaosDecision { Drop = shouldDrop };
                } });
                Connections = new[] { new ConnectionManager(Network.CreateHost(1)),
                    new ConnectionManager(Network.CreateClient(2)) };
                Connections[0].HostSession("Terminal lifetime", 7999);
                Connections[1].JoinSession("fake", 7999);
                Pump(5, false);
                Assert.IsTrue(Connections[1].TryCompleteLobbyWelcome(1, 2, Host.SessionId));
                foreach (var connection in Connections)
                {
                    var session = connection.Session;
                    session.SessionId = Scope.Session; session.MatchId = Scope.Match;
                    // LobbyManager normally applies the welcome's logical identity;
                    // this harness exercises world routing without that UI owner.
                    session.LocalPeerId = session.IsHost ? 1UL : 2UL;
                    foreach (ulong peer in new[] { 1UL, 2UL })
                    {
                        var player = session.GetPlayer(peer) ?? session.AddPlayer(peer, "Pilot " + peer);
                        player.LifeId = 9; player.LoadoutEpoch = 4; player.IsAlive = true;
                    }
                    Assert.IsNotNull(session.GetLocalPlayer());
                    foreach (var phase in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                        Assert.IsTrue(session.StateMachine.TryTransition(phase));
                }
                Inputs = Connections.Select(c => new WorldInputChannel(c.Session, c, Scope,
                    () => Network.Clock.TimeSeconds)).ToArray();
                Channels = Connections.Select(c => new WorldSyncChannel(c.Session, c, Scope,
                    () => Network.Clock.TimeSeconds)).ToArray();
                Adapters = new NativeWorldReplication[2];
                _changed = new Action<WorldRecord>[2]; _removed = new Action<ulong>[2];
                for (int i = 0; i < Adapters.Length; i++)
                {
                    // Keep the methods under test intact. Supply only managed state,
                    // without installing native patch delegates or constructing Unity objects.
                    var adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                    Adapters[i] = adapter;
                    Set(adapter, "_session", Connections[i].Session); Set(adapter, "_states", Channels[i]);
                    Set(adapter, "_inputs", Inputs[i]);
                    InitializeCollections(adapter, "_playerObjects", "_scratch", "_reportedDeaths", "_views",
                        "_targets", "_damageBodies", "_damageParts", "_damageWings");
                    Set(adapter, "_viewSchedule", new NativeViewSchedule());
                    _changed[i] = (Action<WorldRecord>)Delegate.CreateDelegate(typeof(Action<WorldRecord>), adapter,
                        typeof(NativeWorldReplication).GetMethod("OnRecord", Private));
                    _removed[i] = (Action<ulong>)Delegate.CreateDelegate(typeof(Action<ulong>), adapter,
                        typeof(NativeWorldReplication).GetMethod("OnRemoved", Private));
                    Channels[i].World.Changed += _changed[i];
                    Channels[i].World.Removed += _removed[i];
                }
            }

            internal (WorldRecord Actor, WorldRecord Damage) SeedPair(ulong peer = 2, bool actorAlive = true,
                bool destroyed = false, bool confirmed = true)
            {
                var player = Host.GetPlayer(peer) ?? Host.AddPlayer(peer, "Pilot " + peer);
                if (player.LifeId == 0) player.LifeId = 9;
                Host.EndPlayerLife(peer);
                if (confirmed) ((HashSet<(ulong, uint)>)Get(Adapters[0], "_reportedDeaths")).Add((peer, player.LifeId));
                var actor = HostWorld.Create(WorldObjectKind.Aircraft, peer, player.LifeId, "F-16C", ActorState(peer, actorAlive).Serialize());
                var damage = HostWorld.Create(WorldObjectKind.Damage, peer, player.LifeId, "F-16C", DamagePayload(actor.Id, destroyed));
                ((Dictionary<ulong, ulong>)Get(Adapters[0], "_playerObjects")).Add(peer, actor.Id);
                // Seed the association normally made by BindDamage. Real OnRemoved
                // must run ForgetDamage and remove this canonical damage record.
                var bodyType = typeof(NativeWorldReplication).GetNestedType("DamageBody", BindingFlags.NonPublic);
                var body = Activator.CreateInstance(bodyType, true);
                Set(body, "Actor", actor.Id); Set(body, "RecordId", damage.Id);
                Set(body, "Parts", Array.CreateInstance(bodyType.GetField("Parts", Private).FieldType.GetElementType(), 0));
                ((IDictionary)Get(Adapters[0], "_damageBodies")).Add(actor.Id, body);
                return (actor, damage);
            }

            internal void Pump(int frames, bool maintenance = true)
            {
                for (int frame = 0; frame < frames; frame++)
                {
                    Network.AdvanceFrame(.02);
                    if (maintenance && Adapters != null) Adapters[0].UpdatePlayerWorldLifetimes();
                    foreach (var connection in Connections) connection.Update(.02f);
                    if (Inputs != null) foreach (var input in Inputs) input.Update();
                    if (Channels != null) foreach (var channel in Channels) channel.Update(.02f);
                }
            }

            internal void Receive(WorldRecord record) => Connections[1].Router.Route(1, WorldCodec.Record(record));

            public void Dispose()
            {
                // Do not call native teardown on the uninitialized adapters.
                for (int i = 0; i < Channels.Length; i++)
                {
                    Channels[i].World.Changed -= _changed[i]; Channels[i].World.Removed -= _removed[i];
                    Inputs[i].Dispose(); Channels[i].Dispose(); Connections[i].Dispose();
                }
            }
        }

        [Test]
        public void ConfirmedTerminalLife_RemainsInWorldAndInventoriesPastFiveSecondsWithoutVersionChurn()
        {
            using (var s = new Scenario())
            {
                var pair = s.SeedPair(destroyed: true);
                s.Adapters[0].UpdatePlayerWorldLifetimes();
                var terminal = s.HostWorld.Objects[pair.Actor.Id];
                Assert.AreEqual(pair.Actor.Version + 1, terminal.Version);
                var state = WorldActorState.Deserialize(terminal.Payload);
                Assert.IsFalse(state.Alive);
                Assert.AreEqual(4, state.LoadoutEpoch); Assert.AreEqual(37, state.GunAmmo);
                Assert.AreEqual(11, state.Flares); Assert.AreEqual(6, state.Chaff);
                s.Pump(1500); // Thirty simulated seconds, with maintenance every frame.
                Assert.That(s.Inputs[0].HostTime - terminal.CapturedAt, Is.GreaterThan(5));
                Assert.That(s.InventoriesSent, Is.GreaterThanOrEqualTo(10));
                CollectionAssert.AreEquivalent(new[] { pair.Actor.Id, pair.Damage.Id }, s.HostWorld.Objects.Keys);
                CollectionAssert.AreEquivalent(s.HostWorld.Objects.Keys, s.HostWorld.Inventory().Objects.Select(v => v.Id));
                Assert.AreEqual(terminal.Version, s.HostWorld.Objects[pair.Actor.Id].Version);
                Assert.AreEqual(pair.Damage.Version, s.HostWorld.Objects[pair.Damage.Id].Version);
                Assert.AreEqual(terminal.Version, s.ClientWorld.Objects[pair.Actor.Id].Version);
                Assert.AreEqual(pair.Damage.Version, s.ClientWorld.Objects[pair.Damage.Id].Version);
                Assert.IsFalse(s.ClientWorld.IsRetired(pair.Actor.Id));
                Assert.IsFalse(s.ClientWorld.IsRetired(pair.Damage.Id));
            }
        }

        [TestCase(false), TestCase(true)]
        public void InventoriesDuringLostTerminalDamage_StillAllowLateRepairAndRejectReorderedOlderState(bool missBirth)
        {
            using (var s = new Scenario())
            {
                s.DropActor = s.DropDamage = missBirth;
                var pair = s.SeedPair();
                s.Pump(15);
                s.DropDamage = true;
                var terminalDamage = s.HostWorld.Update(pair.Damage.Id, DamagePayload(pair.Actor.Id, true));
                s.Pump(500); // Both final state and repair retransmissions are lost for ten seconds.
                Assert.That(s.Channels[1].RepairRecordsRequested, Is.GreaterThan(0));
                Assert.IsFalse(s.ClientWorld.IsRetired(pair.Actor.Id));
                Assert.IsFalse(s.ClientWorld.IsRetired(pair.Damage.Id));
                if (missBirth) Assert.IsEmpty(s.ClientWorld.Objects);
                else Assert.AreEqual(630, WorldDamageState.Deserialize(s.ClientWorld.Objects[pair.Damage.Id].Payload).Parts[0].Hp);
                s.DropActor = s.DropDamage = false;
                s.Pump(180);
                Assert.IsFalse(WorldActorState.Deserialize(s.ClientWorld.Objects[pair.Actor.Id].Payload).Alive);
                Assert.AreEqual(0, WorldDamageState.Deserialize(s.ClientWorld.Objects[pair.Damage.Id].Payload).Parts[0].Hp);
                Assert.AreEqual(terminalDamage.Version, s.ClientWorld.Objects[pair.Damage.Id].Version);
                // Feed exact delayed application frames through production routing,
                // including a duplicate and the healthy pre-terminal versions.
                s.Receive(terminalDamage); s.Receive(pair.Damage); s.Receive(pair.Actor);
                Assert.AreEqual(terminalDamage.Version, s.ClientWorld.Objects[pair.Damage.Id].Version);
                Assert.IsFalse(WorldActorState.Deserialize(s.ClientWorld.Objects[pair.Actor.Id].Payload).Alive);
                Assert.AreEqual(0, WorldDamageState.Deserialize(s.ClientWorld.Objects[pair.Damage.Id].Payload).Parts[0].Hp);
            }
        }

        [Test]
        public void LossNotYetConfirmed_DoesNotPublishTerminalActorOrRetireDamage()
        {
            using (var s = new Scenario())
            {
                var pair = s.SeedPair(confirmed: false);
                s.Pump(400);
                Assert.AreEqual(2, s.HostWorld.Objects.Count);
                Assert.AreEqual(pair.Actor.Version, s.HostWorld.Objects[pair.Actor.Id].Version);
                Assert.AreEqual(pair.Damage.Version, s.HostWorld.Objects[pair.Damage.Id].Version);
                Assert.IsTrue(WorldActorState.Deserialize(s.HostWorld.Objects[pair.Actor.Id].Payload).Alive);
                ((HashSet<(ulong, uint)>)Get(s.Adapters[0], "_reportedDeaths")).Add((2, 9));
                s.Adapters[0].UpdatePlayerWorldLifetimes();
                Assert.IsFalse(WorldActorState.Deserialize(s.HostWorld.Objects[pair.Actor.Id].Payload).Alive);
                Assert.AreEqual(pair.Actor.Version + 1, s.HostWorld.Objects[pair.Actor.Id].Version);
            }
        }

        [TestCase(false), TestCase(true)]
        public void ReplacementLifeOrRemovedMembership_RetiresActorAndDamageThroughActualCallbacks(bool removeMember)
        {
            using (var s = new Scenario())
            {
                var old = s.SeedPair(destroyed: true);
                s.Pump(350);
                var removals = new List<ulong>(); s.HostWorld.Removed += removals.Add;
                if (removeMember) s.Host.RemovePlayer(2);
                else Assert.AreEqual(10u, s.Host.BeginPlayerLife(2));
                s.Adapters[0].UpdatePlayerWorldLifetimes();
                CollectionAssert.AreEquivalent(new[] { old.Actor.Id, old.Damage.Id }, removals);
                Assert.IsEmpty(s.HostWorld.Objects);
                Assert.IsEmpty((IDictionary)Get(s.Adapters[0], "_damageBodies"));
                Assert.IsEmpty((IDictionary)Get(s.Adapters[0], "_playerObjects"));
                if (removeMember) { s.Host.AddPlayer(2, "Returning pilot"); Assert.IsTrue(s.Host.ApplyHostLife(2, 10)); }
                Assert.IsTrue(s.Client.ApplyHostLife(2, 10));
                var current = s.SeedPair();
                s.Host.GetPlayer(2).IsAlive = true;
                // New native birth is outside this test; leave its live restore path to Unity.
                s.Pump(30, false);
                Assert.IsTrue(s.ClientWorld.IsRetired(old.Actor.Id));
                Assert.IsTrue(s.ClientWorld.IsRetired(old.Damage.Id));
                s.Receive(old.Actor); s.Receive(old.Damage);
                s.Connections[1].Router.Route(1, WorldCodec.Remove(Scope, old.Actor.Id));
                s.Connections[1].Router.Route(1, WorldCodec.Remove(Scope, old.Damage.Id));
                CollectionAssert.AreEquivalent(new[] { current.Actor.Id, current.Damage.Id }, s.ClientWorld.Objects.Keys);
                Assert.AreEqual(10u, s.Client.GetLocalPlayer().LifeId);
                Assert.IsTrue(s.Client.GetLocalPlayer().IsAlive);
                Assert.AreEqual(GameState.InGame, s.Client.StateMachine.CurrentState);
                Assert.AreEqual(630, WorldDamageState.Deserialize(s.ClientWorld.Objects[current.Damage.Id].Payload).Parts[0].Hp);
                Set(s.Adapters[1], "_localAircraftForLife", new Func<uint, UniAircraft>(_ => {
                    Assert.Fail("A retired life must not look up the newer native aircraft"); return null;
                }));
                Assert.IsFalse((bool)Invoke(s.Adapters[1], "TryBindLocalDamageBody", old.Actor));
            }
        }

        [Test]
        public void RepeatedLifeReplacement_KeepsOneActorDamagePairPerRetainedPlayer()
        {
            using (var s = new Scenario())
            {
                var peers = new[] { 1UL, 2UL, 3UL };
                var retired = new HashSet<ulong>();
                for (int generation = 0; generation < 24; generation++)
                {
                    if (generation != 0)
                    {
                        foreach (ulong id in s.HostWorld.Objects.Keys) retired.Add(id);
                        foreach (ulong peer in peers) s.Host.BeginPlayerLife(peer);
                        s.Adapters[0].UpdatePlayerWorldLifetimes();
                        Assert.IsEmpty(s.HostWorld.Objects);
                    }
                    foreach (ulong peer in peers) s.SeedPair(peer, actorAlive: false, destroyed: true);
                    s.Network.Advance(7);
                    s.Adapters[0].UpdatePlayerWorldLifetimes();
                    s.Adapters[0].UpdatePlayerWorldLifetimes();
                    Assert.AreEqual(6, s.HostWorld.Objects.Count);
                    Assert.AreEqual(3, ((IDictionary)Get(s.Adapters[0], "_damageBodies")).Count);
                    Assert.AreEqual(3, ((IDictionary)Get(s.Adapters[0], "_playerObjects")).Count);
                    foreach (var record in s.HostWorld.Objects.Values)
                    {
                        Assert.IsFalse(retired.Contains(record.Id));
                        Assert.AreEqual(s.Host.GetPlayer(record.Owner).LifeId, record.Life);
                        Assert.AreEqual(1u, record.Version, "Already-terminal records must not churn");
                    }
                    Assert.AreEqual(6, s.HostWorld.Inventory().Objects.Length);
                }
                foreach (ulong peer in peers) s.Host.RemovePlayer(peer);
                s.Adapters[0].UpdatePlayerWorldLifetimes();
                Assert.IsEmpty(s.HostWorld.Objects);
                Assert.IsEmpty((IDictionary)Get(s.Adapters[0], "_damageBodies"));
            }
        }

        [TestCase("null"), TestCase("kind"), TestCase("session"), TestCase("match"), TestCase("owner")]
        [TestCase("zero-life"), TestCase("old-life"), TestCase("future-life"), TestCase("missing-player")]
        [TestCase("disposed"), TestCase("inactive")]
        public void LocalDamageBinding_RejectsWrongIdentityBeforeNativeLookup(string rejection)
        {
            using (var s = new Scenario())
            {
                var scope = rejection == "session" ? new WorldScope(43, 7)
                    : rejection == "match" ? new WorldScope(42, 8) : Scope;
                uint life = rejection == "zero-life" ? 0u : rejection == "old-life" ? 8u : rejection == "future-life" ? 10u : 9u;
                var actor = rejection == "null" ? null : new WorldRecord(scope, 12, 1,
                    rejection == "kind" ? WorldObjectKind.Vehicle : WorldObjectKind.Aircraft,
                    rejection == "owner" ? 1UL : 2UL, life, "F-16C", ActorState(2, false).Serialize());
                if (rejection == "missing-player") s.Client.RemovePlayer(2);
                if (rejection == "disposed") Set(s.Adapters[1], "_disposed", true);
                if (rejection == "inactive") s.Channels[1].Reset(default);
                Set(s.Adapters[1], "_localAircraftForLife", new Func<uint, UniAircraft>(_ => {
                    Assert.Fail("Invalid actor must be rejected before native lookup"); return null;
                }));
                Assert.IsFalse((bool)Invoke(s.Adapters[1], "TryBindLocalDamageBody", actor));
            }
        }

        [TestCase(false), TestCase(true)]
        public void MissingNativeBirth_RetriesExactLifeLookupEvenAfterLoss(bool ended)
        {
            using (var s = new Scenario())
            {
                if (ended) { s.Client.EndPlayerLife(2); Assert.IsTrue(s.Client.StateMachine.TryTransition(GameState.Respawning)); }
                var actor = new WorldRecord(Scope, 12, 1, WorldObjectKind.Aircraft, 2, 9, "F-16C", ActorState(2, !ended).Serialize());
                s.Receive(actor);
                int attempts = 0;
                Set(s.Adapters[1], "_localAircraftForLife", new Func<uint, UniAircraft>(life => {
                    Assert.AreEqual(9u, life); attempts++; return null;
                }));
                Assert.IsFalse((bool)Invoke(s.Adapters[1], "TryBindLocalDamageBody", actor));
                Assert.IsFalse((bool)Invoke(s.Adapters[1], "TryBindLocalDamageBody", actor));
                Assert.AreEqual(2, attempts);
                CollectionAssert.AreEqual(actor.Payload, s.ClientWorld.Objects[actor.Id].Payload);
                Assert.AreEqual(1u, s.ClientWorld.Objects[actor.Id].Version);
                Assert.IsEmpty((IDictionary)Get(s.Adapters[1], "_damageBodies"));
            }
        }

        private static SpawnManager Spawn(GameSession session, UniAircraft local)
        {
            var spawn = (SpawnManager)FormatterServices.GetUninitializedObject(typeof(SpawnManager));
            Set(spawn, "_session", session); Set(spawn, "_localAircraft", local);
            Set(spawn, "_localAircraftIdentity", (session.MatchId, session.GetLocalPlayer().LifeId));
            return spawn;
        }

        private static UniAircraft ManagedAircraft()
            => (UniAircraft)FormatterServices.GetUninitializedObject(typeof(UniAircraft));

        [Test]
        public void ExistingLocalHusk_IsFoundAfterLossWithoutAnyWorldBirthAndRequiresExactMatchAndLife()
        {
            using (var s = new Scenario())
            {
                var aircraft = ManagedAircraft();
                var spawn = Spawn(s.Client, aircraft);
                Assert.IsTrue(ReferenceEquals(aircraft, spawn.GetLocalAircraftForLife(9)));
                s.Client.EndPlayerLife(2);
                Assert.IsTrue(spawn.ConfirmLocalAircraftLoss(9));
                Assert.IsTrue(ReferenceEquals(spawn.LocalAircraft, null));
                Assert.IsEmpty(s.ClientWorld.Objects, "No canonical aircraft birth was received");
                Assert.IsTrue(ReferenceEquals(aircraft, spawn.GetLocalAircraftForLife(9)));
                Assert.IsTrue(ReferenceEquals(null, spawn.GetLocalAircraftForLife(0)));
                Assert.IsTrue(ReferenceEquals(null, spawn.GetLocalAircraftForLife(8)));
                Assert.IsTrue(ReferenceEquals(null, spawn.GetLocalAircraftForLife(10)));
                s.Client.MatchId++;
                Assert.IsTrue(ReferenceEquals(null, spawn.GetLocalAircraftForLife(9)));
                s.Client.MatchId--;
                Set(spawn, "_disposed", true);
                Assert.IsTrue(ReferenceEquals(null, spawn.GetLocalAircraftForLife(9)));
                Set(spawn, "_disposed", false); s.Client.RemovePlayer(2);
                Assert.IsTrue(ReferenceEquals(null, spawn.GetLocalAircraftForLife(9)));
            }
        }

        [Test]
        public void NewActiveAircraft_TakesPriorityAndOldLifeCannotResolveIt()
        {
            using (var s = new Scenario())
            {
                var old = ManagedAircraft(); var current = ManagedAircraft();
                var spawn = Spawn(s.Client, old);
                s.Client.EndPlayerLife(2); Assert.IsTrue(spawn.ConfirmLocalAircraftLoss(9));
                Assert.IsTrue(s.Client.ApplyHostLife(2, 10));
                Set(spawn, "_localAircraft", current);
                Set(spawn, "_localAircraftIdentity", (s.Client.MatchId, 10u));
                Assert.IsTrue(ReferenceEquals(current, spawn.GetLocalAircraftForLife(10)));
                Assert.IsTrue(ReferenceEquals(null, spawn.GetLocalAircraftForLife(9)));
            }
        }

        [Test]
        public void NewLifeLostBeforeNativeBirth_CannotRelabelPreviousLifesHusk()
        {
            using (var s = new Scenario())
            {
                var old = ManagedAircraft();
                var spawn = Spawn(s.Client, old);
                s.Client.EndPlayerLife(2); Assert.IsTrue(spawn.ConfirmLocalAircraftLoss(9));
                Assert.IsTrue(ReferenceEquals(old, spawn.GetLocalAircraftForLife(9)));
                Assert.IsTrue(s.Client.ApplyHostLife(2, 10));
                s.Client.EndPlayerLife(2); Assert.IsTrue(spawn.ConfirmLocalAircraftLoss(10));
                Assert.IsTrue(ReferenceEquals(null, spawn.GetLocalAircraftForLife(10)),
                    "The loss notification for a birth that never happened must not relabel the previous life's husk");
                Assert.IsTrue(ReferenceEquals(null, spawn.GetLocalAircraftForLife(9)));
            }
        }

        [TestCase(false), TestCase(true)]
        public void StaleActiveAircraft_CannotBeLookedUpOrEndCurrentLife(bool changedMatch)
        {
            using (var s = new Scenario())
            {
                var old = ManagedAircraft();
                var spawn = Spawn(s.Client, old);
                if (changedMatch) s.Client.MatchId++;
                else Assert.IsTrue(s.Client.ApplyHostLife(2, 10));
                uint life = s.Client.GetLocalPlayer().LifeId;
                int notifications = 0; spawn.OnPlayerDied += () => notifications++;
                Assert.IsTrue(ReferenceEquals(null, spawn.GetLocalAircraftForLife(life)));
                Invoke(spawn, "HandleAircraftDestroyed", old);
                Assert.IsTrue(s.Client.GetLocalPlayer().IsAlive);
                Assert.AreEqual(life, s.Client.GetLocalPlayer().LifeId);
                Assert.AreEqual(0, notifications);
                Assert.IsTrue(ReferenceEquals(old, spawn.LocalAircraft));
            }
        }
    }
}
