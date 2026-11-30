using System;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx.Logging;
using Falcon.UniversalAircraft;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class LocalAircraftRepairScopeTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static GameSession Flying(bool host = false)
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("LocalAircraftRepairScope"));
            var session = new GameSession(host) { SessionId = 42, MatchId = 7, LocalPeerId = 2 };
            var player = session.AddPlayer(2, "Pilot");
            player.LifeId = 9; player.LoadoutEpoch = 4; player.IsAlive = true;
            player.ParticipatedMatch = 7; player.AwaitingFirstAircraft = false;
            player.SelectedAircraft = "Queued aircraft"; player.SelectedLoadout = "Next loadout";
            player.SelectedAirfield = "Next airfield"; player.Kills = 3; player.Deaths = 5; player.Assists = 2;
            foreach (var phase in new[] { host ? GameState.HostingLobby : GameState.ClientLobby,
                GameState.Loading, GameState.Spawning, GameState.InGame })
                Assert.IsTrue(session.StateMachine.TryTransition(phase));
            return session;
        }

        private static WorldRecord Actor(uint version = 10, uint epoch = 4, bool alive = true,
            uint life = 9, ulong owner = 2, ulong id = 12, WorldScope? scope = null,
            WorldObjectKind kind = WorldObjectKind.Aircraft, string type = "AV8B", ulong motionOwner = 2)
            => new WorldRecord(scope ?? Scope, id, version, kind, owner, life, type,
                new WorldActorState { Alive = alive, LoadoutEpoch = epoch, Loadout = "Current loadout",
                    Motion = new AircraftStatePacket { PlayerId = motionOwner, RotW = 1, PosY = 500 },
                    GunAmmo = 37, Flares = 11, Chaff = 6 }.Serialize());

        private static void Set(object owner, string name, object value)
            => owner.GetType().GetField(name, Private).SetValue(owner, value);

        private static SpawnManager Spawner(GameSession session, UniAircraft root = null)
        {
            var spawn = (SpawnManager)FormatterServices.GetUninitializedObject(typeof(SpawnManager));
            Set(spawn, "_session", session); Set(spawn, "_localAircraft", root);
            Set(spawn, "_localAircraftIdentity", (session.MatchId, session.GetLocalPlayer().LifeId));
            return spawn;
        }

        [TestCase(false), TestCase(true)]
        public void NewerSameLifeVersionIsAllowed_QueuedNextFlightAndScoreStayUnchanged(bool host)
        {
            using (var session = Flying(host))
            {
                var original = Actor();
                Assert.IsTrue(SpawnManager.IsSameLifeRepairCurrent(session, original, Actor(version: 11), 4));
                var player = session.GetLocalPlayer();
                Assert.AreEqual(9, player.LifeId); Assert.AreEqual(4, player.LoadoutEpoch);
                Assert.AreEqual("Queued aircraft", player.SelectedAircraft);
                Assert.AreEqual("Next loadout", player.SelectedLoadout); Assert.AreEqual("Next airfield", player.SelectedAirfield);
                Assert.AreEqual(3, player.Kills); Assert.AreEqual(5, player.Deaths); Assert.AreEqual(2, player.Assists);
                Assert.AreEqual(GameState.InGame, session.StateMachine.CurrentState);
                Assert.IsFalse(session.RestoreAircraftOnJoin);
            }
        }

        [TestCase("retired"), TestCase("older_version"), TestCase("new_actor"), TestCase("new_life")]
        [TestCase("new_epoch"), TestCase("dead"), TestCase("wrong_owner"), TestCase("wrong_motion_owner")]
        [TestCase("wrong_kind"), TestCase("new_match"), TestCase("new_session"), TestCase("changed_type")]
        public void DelayedRepairCannotCrossCanonicalBoundaries(string change)
        {
            using (var session = Flying())
            {
                var requested = Actor();
                WorldRecord current = Actor(version: 11);
                switch (change)
                {
                    case "retired": current = null; break;
                    case "older_version": current = Actor(version: 9); break;
                    case "new_actor": current = Actor(id: 99); break;
                    case "new_life": current = Actor(life: 10); break;
                    case "new_epoch": current = Actor(epoch: 5); break;
                    case "dead": current = Actor(alive: false); break;
                    case "wrong_owner": current = Actor(owner: 3); break;
                    case "wrong_motion_owner": current = Actor(motionOwner: 3); break;
                    case "wrong_kind": current = Actor(kind: WorldObjectKind.CampaignAircraft); break;
                    case "new_match": current = Actor(scope: new WorldScope(42, 8)); break;
                    case "new_session": current = Actor(scope: new WorldScope(43, 7)); break;
                    case "changed_type": current = Actor(type: "Su25"); break;
                }
                Assert.IsFalse(SpawnManager.IsSameLifeRepairCurrent(session, requested, current, 4));
            }
        }

        [TestCase("new_life"), TestCase("new_epoch"), TestCase("death"), TestCase("joining")]
        [TestCase("restoring"), TestCase("first_spawn"), TestCase("not_participating"), TestCase("disconnected")]
        [TestCase("lobby"), TestCase("new_match"), TestCase("new_session")]
        public void EveryContinuationRechecksCurrentAdmissionAndLife(string change)
        {
            using (var session = Flying())
            {
                var original = Actor();
                Assert.IsTrue(SpawnManager.IsSameLifeRepairCurrent(session, original, original, 4));
                var player = session.GetLocalPlayer();
                switch (change)
                {
                    case "new_life": session.ApplyHostLife(2, 10); break;
                    case "new_epoch": player.LoadoutEpoch = 5; break;
                    case "death": session.EndPlayerLife(2); break;
                    case "joining": player.IsJoiningMission = true; break;
                    case "restoring": session.RestoreAircraftOnJoin = true; break;
                    case "first_spawn": player.AwaitingFirstAircraft = true; break;
                    case "not_participating": player.ParticipatedMatch = 6; break;
                    case "disconnected": player.IsConnected = false; break;
                    case "lobby": session.StateMachine.TryTransition(GameState.ReturningToLobby); break;
                    case "new_match": session.MatchId = 8; break;
                    case "new_session": session.SessionId = 43; break;
                }
                Assert.IsFalse(SpawnManager.IsSameLifeRepairCurrent(session, original, original, 4));
            }
        }

        [Test]
        public void DestructiveReferenceCheckUsesManagedIdentity_NotUnityNullEquality()
        {
            using (var session = Flying())
            {
                // No Unity methods are invoked: both are deliberately unbacked
                // wrappers, exercising exact reference ownership before native work.
                var expected = (UniAircraft)FormatterServices.GetUninitializedObject(typeof(UniAircraft));
                var different = (UniAircraft)FormatterServices.GetUninitializedObject(typeof(UniAircraft));
                var spawn = Spawner(session, expected);
                Assert.IsTrue(spawn.OwnsLocalAircraftReference(Actor(), expected));
                Assert.IsFalse(spawn.OwnsLocalAircraftReference(Actor(), different));
                Assert.IsFalse(spawn.OwnsLocalAircraftReference(Actor(), null));
                Assert.IsFalse(spawn.OwnsLocalAircraftReference(Actor(life: 10), expected));
                Assert.IsFalse(spawn.OwnsLocalAircraftReference(Actor(scope: new WorldScope(42, 8)), expected));
            }
        }

        [Test]
        public void OldRepairInputGateCannotOwnNewLifeSessionManagerOrWorld()
        {
            using (var session = Flying())
            using (var another = Flying())
            {
                var runner = (PluginRunner)FormatterServices.GetUninitializedObject(typeof(PluginRunner));
                var world = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                var spawn = Spawner(session);
                Set(runner, "_activeSession", session); Set(runner, "_world", world); Set(runner, "_spawnManager", spawn);
                var type = typeof(PluginRunner).GetNestedType("LocalAircraftRepairOperation", BindingFlags.NonPublic);
                var operation = Activator.CreateInstance(type, true);
                Set(operation, "Session", session); Set(operation, "World", world); Set(operation, "Spawner", spawn);
                Set(operation, "Repair", new SpawnManager.LocalAircraftRepair { Record = Actor() });
                Set(runner, "_localAircraftRepair", operation);
                Func<bool> pending = () => (bool)typeof(PluginRunner).GetProperty("LocalAircraftRepairPending", Private).GetValue(runner);
                Assert.IsTrue(pending());
                session.GetLocalPlayer().LoadoutEpoch = 5;
                Assert.IsTrue(pending(), "in-flight rearm must remain gated until the operation safely fails/cancels");
                session.ApplyHostLife(2, 10);
                Assert.IsFalse(pending(), "the old repair must never gate a newer host-issued life");
                session.GetLocalPlayer().LifeId = 9;
                Set(runner, "_activeSession", another); Assert.IsFalse(pending());
                Set(runner, "_activeSession", session);
                Set(runner, "_spawnManager", Spawner(session)); Assert.IsFalse(pending());
                Set(runner, "_spawnManager", spawn);
                Set(runner, "_world", FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication))); Assert.IsFalse(pending());
            }
        }

        [Test]
        public void RepairDoesNotNeedOrPermitAnInGameToSpawningTransition()
        {
            using (var session = Flying())
            {
                Assert.IsFalse(session.StateMachine.TryTransition(GameState.Spawning));
                Assert.IsTrue(SpawnManager.IsSameLifeRepairCurrent(session, Actor(), Actor(), 4));
            }
        }
    }
}
