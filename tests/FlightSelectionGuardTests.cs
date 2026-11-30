using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;
using GameState = TCAMultiplayer.Core.GameState;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class FlightSelectionGuardTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);
        private readonly Dictionary<FieldInfo, object> _saved = new Dictionary<FieldInfo, object>();
        private Func<float> _previousTime;

        public static List<string> AircraftNames() => new List<string> { "AV8B", "Su25VVS" };
        public static List<string> LoadoutNames(string aircraft) => new List<string> { "Current stores", "Next stores" };

        [SetUp]
        public void SetUp()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("FlightSelectionGuard"));
            _previousTime = LobbyManager.TimeProvider;
            LobbyManager.TimeProvider = () => 0;
            // Supply deterministic metadata without accessing installed game data.
            SaveAndSet(typeof(LoadoutHelper), "_initialized", true);
            SaveAndSet(typeof(LoadoutHelper), "_getAircraftNamesMethod", GetType().GetMethod(nameof(AircraftNames)));
            SaveAndSet(typeof(LoadoutHelper), "_getLoadoutNamesMethod", GetType().GetMethod(nameof(LoadoutNames)));
            foreach (string name in new[] { "LastAircraft", "LastLoadout", "LastAirfield" })
                SaveAndSet(typeof(ModConfig), "<" + name + ">k__BackingField", null);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var item in _saved) item.Key.SetValue(null, item.Value);
            _saved.Clear();
            LobbyManager.TimeProvider = _previousTime;
        }

        private void SaveAndSet(Type type, string name, object value)
        {
            var field = type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
            _saved.Add(field, field.GetValue(null)); field.SetValue(null, value);
        }

        private sealed class Pilot : IDisposable
        {
            internal readonly GameSession Session;
            internal readonly ConnectionManager Connection;
            internal readonly LobbyManager Lobby;
            internal readonly WorldSyncChannel States;
            internal PlayerInfo Local => Session.GetLocalPlayer();
            internal WorldRecord Canonical => States.World.Objects[1];
            private uint _revision;

            internal Pilot(bool host = false, bool inFlight = false)
            {
                Session = new GameSession(host) { SessionId = Scope.Session, MatchId = Scope.Match, LocalPeerId = host ? 1UL : 2UL };
                Session.StateMachine.TryTransition(host ? GameState.HostingLobby : GameState.ClientLobby);
                Session.AddPlayer(1, "Host").IsModsVerified = true;
                Session.AddPlayer(2, "Client").IsModsVerified = true;
                Local.SelectedAircraft = "AV8B"; Local.SelectedLoadout = "Current stores";
                Local.SelectedAirfield = "NazrinAirfield";
                Local.LifeId = 9; Local.LoadoutEpoch = 4; Local.IsAlive = true;
                Local.ParticipatedMatch = Scope.Match; Local.IsLoaded = inFlight;
                Local.Kills = 3; Local.Deaths = 5;
                if (inFlight)
                    foreach (var state in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                        Assert.IsTrue(Session.StateMachine.TryTransition(state));
                Connection = new ConnectionManager(new FakeNetworkHarness().CreateTransport(Session.LocalPeerId, host));
                Lobby = new LobbyManager(Session, Connection, Connection.Router);
                States = new WorldSyncChannel(Session, Connection, Scope);
                var actor = new WorldActorState {
                    Motion = new AircraftStatePacket { PlayerId = Local.PeerId, AircraftType = "AV8B", RotW = 1 },
                    Alive = true, LoadoutEpoch = 4, Loadout = "Current stores", GunAmmo = 37,
                    Flares = 11, Chaff = 6, AmmoBelt = "Armor Piercing", AmmoBeltCursor = 7,
                    Stores = new[] { new WorldStoreSlot { Station = 2, Type = "AIM9", Count = 1 } }
                };
                if (host) States.World.Create(WorldObjectKind.Aircraft, Local.PeerId, 9, "AV8B", actor.Serialize());
                else Connection.Router.Route(1, WorldCodec.Record(new WorldRecord(Scope, 1, 1,
                    WorldObjectKind.Aircraft, Local.PeerId, 9, "AV8B", actor.Serialize())));
                Assert.AreEqual(1, States.World.Objects.Count);
            }

            internal void ReceiveRoster()
            {
                Connection.Router.Route(1, PacketSerializer.Serialize(PacketType.LobbyState,
                    PacketSerializer.SerializeLobbyState(new LobbyStatePacket {
                        Revision = ++_revision, ActiveMatch = Scope.Match, GameStarted = true, MapName = "ActionIsland2",
                        Players = new[] {
                            new LobbyPlayerInfo { PeerId = 1, PlayerName = "Host", IsHost = true, IsModsVerified = true },
                            new LobbyPlayerInfo { PeerId = 2, PlayerName = "Client", HasSessionState = true,
                                HasModCompatibilityState = true, IsModsVerified = true, IsConnected = true,
                                SelectedAircraft = "AV8B", SelectedLoadout = "Current stores", SelectedAirfield = "NazrinAirfield",
                                ParticipatedMatch = Local.ParticipatedMatch, LifeId = Local.LifeId, LoadoutEpoch = Local.LoadoutEpoch,
                                IsAlive = Local.IsAlive, IsAwaitingRespawn = Local.IsAwaitingRespawn,
                                IsLoaded = Local.IsLoaded, IsJoiningMission = Local.IsJoiningMission, Kills = 3, Deaths = 5 }
                        }
                    })));
            }

            internal void BeginJoin()
            {
                Lobby.JoinRunningMission();
                Assert.AreNotEqual(0UL, Lobby.CurrentJoinOperation);
                Control(SessionStep.Begin, PacketSerializer.SerializeLobbyStartGame(new LobbyStartGamePacket {
                    MatchId = Scope.Match, MapName = "ActionIsland2"
                }));
                Assert.AreEqual(GameState.Loading, Session.StateMachine.CurrentState);
            }

            internal void CatchUp()
            {
                Lobby.SendLoadingComplete(Scope.Match);
                Assert.AreEqual(GameState.CatchingUp, Session.StateMachine.CurrentState);
                bool baselineReceived = false;
                Lobby.AcceptJoinBaseline = _ => baselineReceived = true;
                Lobby.JoinBaselineApplied = () => baselineReceived;
                Control(SessionStep.Baseline, WorldCodec.Inventory(new WorldInventory {
                    Scope = Scope, Sequence = 1, HighWater = 1, Objects = new[] { new WorldVersion(1, 1) }
                }));
                Lobby.Update();
            }

            internal void Control(SessionStep step, byte[] data = null, ulong? operation = null)
                => Connection.Router.Route(1, new SessionControl { Session = Scope.Session, Match = Scope.Match,
                    Operation = operation ?? Lobby.CurrentJoinOperation, Step = step, Data = data ?? Array.Empty<byte>(),
                    Life = Local.LifeId, RestoreAircraft = true }.Encode());

            internal void SelectNext()
            {
                // Exercise the same public entry points used by the F8 menu.
                Lobby.SetAircraft("Su25VVS"); Lobby.SetLoadout("Next stores");
            }

            internal void AssertSelection(string aircraft, string loadout)
            {
                Assert.AreEqual(aircraft, Local.SelectedAircraft);
                Assert.AreEqual(loadout, Local.SelectedLoadout);
            }

            internal void AssertCanonicalUnchanged()
            {
                Assert.AreEqual(1u, Canonical.Version); Assert.AreEqual(9u, Canonical.Life);
                Assert.AreEqual("AV8B", Canonical.Archetype);
                var actor = WorldActorState.Deserialize(Canonical.Payload);
                Assert.AreEqual("Current stores", actor.Loadout); Assert.AreEqual(4u, actor.LoadoutEpoch);
                Assert.AreEqual(37, actor.GunAmmo); Assert.AreEqual(11, actor.Flares); Assert.AreEqual(6, actor.Chaff);
                Assert.AreEqual("Armor Piercing", actor.AmmoBelt); Assert.AreEqual(7, actor.AmmoBeltCursor);
                Assert.AreEqual(1, actor.Stores.Length); Assert.AreEqual("AIM9", actor.Stores[0].Type);
                Assert.AreEqual(1, actor.Stores[0].Count);
            }

            public void Dispose() { Lobby.Dispose(); States.Dispose(); Connection.Dispose(); Session.Dispose(); }
        }

        [TestCase(false), TestCase(true)]
        public void InGameAfterActiveRoster_PublicSettersQueueNextFlight_KeepCurrentCanonicalAircraft(bool staleRestoreFlag)
        {
            using (var pilot = new Pilot(inFlight: true))
            {
                pilot.Session.RestoreAircraftOnJoin = staleRestoreFlag;
                pilot.ReceiveRoster();
                Assert.IsTrue(pilot.Lobby.HostGameInProgress, "the active host roster must precede selection");
                Assert.IsFalse(pilot.Lobby.RestoringExistingAircraft, "the menu must expose ordinary flight selection");
                pilot.SelectNext(); pilot.AssertSelection("Su25VVS", "Next stores");
                pilot.ReceiveRoster(); pilot.AssertSelection("Su25VVS", "Next stores");
                var pose = new AircraftStatePacket { PlayerId = 2, AircraftType = "AV8B", RotW = 1 };
                Assert.IsTrue(NativeWorldReplication.TrySelectAircraftState(pilot.Canonical, pilot.Local, Scope, 9, ref pose, out var actor));
                Assert.AreEqual("Current stores", actor.Loadout);
                pose.AircraftType = "Su25VVS";
                Assert.IsFalse(NativeWorldReplication.TrySelectAircraftState(pilot.Canonical, pilot.Local, Scope, 9, ref pose, out _));
                Assert.AreEqual(9u, pilot.Local.LifeId); Assert.AreEqual(4u, pilot.Local.LoadoutEpoch);
                pilot.AssertCanonicalUnchanged();
            }
        }

        [TestCase(GameState.ClientLobby), TestCase(GameState.Loading)]
        [TestCase(GameState.CatchingUp), TestCase(GameState.Spawning)]
        public void LivingRejoin_WaitingAdmissionAndNativeRestore_ProtectExistingSelection(GameState phase)
        {
            using (var pilot = new Pilot())
            {
                pilot.Session.IsReturningPlayer = true;
                pilot.ReceiveRoster();
                if (phase != GameState.ClientLobby) pilot.BeginJoin();
                if (phase == GameState.CatchingUp || phase == GameState.Spawning) pilot.CatchUp();
                if (phase == GameState.Spawning) pilot.Control(SessionStep.Enter);
                Assert.AreEqual(phase, pilot.Session.StateMachine.CurrentState);
                Assert.IsTrue(pilot.Lobby.RestoringExistingAircraft);
                pilot.SelectNext(); pilot.AssertSelection("AV8B", "Current stores");
                Assert.AreEqual(9u, pilot.Local.LifeId); Assert.AreEqual(4u, pilot.Local.LoadoutEpoch);
                if (phase == GameState.Spawning)
                {
                    Assert.IsTrue(pilot.Session.RestoreAircraftOnJoin);
                    Assert.IsTrue(SpawnManager.TryResolveAircraftSelection(pilot.Session, pilot.Canonical, out var type, out var loadout, out var belt));
                    Assert.AreEqual("AV8B", type); Assert.AreEqual("Current stores", loadout); Assert.AreEqual("Armor Piercing", belt);
                }
                pilot.AssertCanonicalUnchanged();
            }
        }

        [Test]
        public void LivingRejoin_AfterFlightAdmissionAndAnotherRoster_PublicSelectionWorksAgain()
        {
            using (var pilot = new Pilot())
            {
                pilot.Session.IsReturningPlayer = true;
                pilot.ReceiveRoster(); pilot.BeginJoin(); pilot.CatchUp(); pilot.Control(SessionStep.Enter);
                Assert.IsTrue(pilot.Session.RestoreAircraftOnJoin);
                Assert.IsTrue(pilot.Session.StateMachine.TryTransition(GameState.InGame));
                pilot.ReceiveRoster();
                Assert.IsFalse(pilot.Lobby.RestoringExistingAircraft);
                pilot.SelectNext(); pilot.AssertSelection("Su25VVS", "Next stores");
                pilot.AssertCanonicalUnchanged();
            }
        }

        [Test]
        public void CancelledLivingRejoin_StillProtectsReservedAircraft_RejectsDelayedEntry()
        {
            using (var pilot = new Pilot())
            {
                pilot.ReceiveRoster(); pilot.BeginJoin(); pilot.CatchUp();
                ulong cancelled = pilot.Lobby.CurrentJoinOperation;
                pilot.Lobby.CancelMissionJoin(); pilot.Control(SessionStep.Enter, operation: cancelled);
                Assert.AreEqual(GameState.ClientLobby, pilot.Session.StateMachine.CurrentState);
                Assert.AreEqual(0UL, pilot.Lobby.CurrentJoinOperation);
                Assert.IsFalse(pilot.Session.RestoreAircraftOnJoin);
                Assert.IsTrue(pilot.Lobby.RestoringExistingAircraft);
                pilot.SelectNext(); pilot.AssertSelection("AV8B", "Current stores");
                pilot.AssertCanonicalUnchanged();
            }
        }

        [TestCase(false), TestCase(true)]
        public void CancelledFirstEntry_WithoutReservedAircraft_CanChangeSelection(bool unusedLifeGrant)
        {
            using (var pilot = new Pilot())
            {
                pilot.States.Reset(Scope);
                pilot.Local.LifeId = unusedLifeGrant ? 9u : 0;
                pilot.Local.IsAlive = unusedLifeGrant; pilot.Local.AwaitingFirstAircraft = unusedLifeGrant;
                pilot.Local.ParticipatedMatch = unusedLifeGrant ? Scope.Match : 0;
                pilot.ReceiveRoster(); pilot.BeginJoin(); pilot.Lobby.CancelMissionJoin();
                Assert.AreEqual(GameState.ClientLobby, pilot.Session.StateMachine.CurrentState);
                Assert.IsFalse(pilot.Lobby.RestoringExistingAircraft);
                pilot.SelectNext(); pilot.AssertSelection("Su25VVS", "Next stores");
            }
        }

        [Test]
        public void RespawningAndNewHostIssuedLife_AfterRoster_PublicSelectionRemainsAvailable()
        {
            using (var pilot = new Pilot(inFlight: true))
            {
                pilot.Session.EndPlayerLife(2);
                Assert.IsTrue(pilot.Session.StateMachine.TryTransition(GameState.Respawning));
                pilot.ReceiveRoster();
                Assert.IsFalse(pilot.Lobby.RestoringExistingAircraft);
                pilot.SelectNext(); pilot.AssertSelection("Su25VVS", "Next stores");
                Assert.IsTrue(pilot.Session.ApplyHostLife(2, 10));
                Assert.IsTrue(pilot.Session.StateMachine.TryTransition(GameState.Spawning));
                pilot.ReceiveRoster();
                Assert.IsFalse(pilot.Lobby.RestoringExistingAircraft, "a fresh spawn is not restoration of the old aircraft");
                pilot.Lobby.SetAircraft("AV8B"); pilot.Lobby.SetLoadout("Current stores");
                pilot.AssertSelection("AV8B", "Current stores");
                pilot.SelectNext();
                Assert.IsTrue(SpawnManager.TryResolveAircraftSelection(pilot.Session, pilot.Canonical, out var type, out var loadout, out var belt));
                Assert.AreEqual("Su25VVS", type); Assert.AreEqual("Next stores", loadout); Assert.IsNull(belt);
                Assert.AreEqual(10u, pilot.Local.LifeId); Assert.AreEqual(1u, pilot.Local.LoadoutEpoch);
                pilot.AssertCanonicalUnchanged();
            }
        }

        [Test]
        public void HostInGame_PublicSelectionStillQueuesNextFlight()
        {
            using (var pilot = new Pilot(host: true, inFlight: true))
            {
                Assert.IsFalse(pilot.Lobby.RestoringExistingAircraft);
                pilot.SelectNext(); pilot.AssertSelection("Su25VVS", "Next stores");
                pilot.AssertCanonicalUnchanged();
            }
        }
    }
}
