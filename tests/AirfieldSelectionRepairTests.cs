using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using Falcon.Game2;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Tests.TestDoubles;
using UnityEngine;
using GameState = TCAMultiplayer.Core.GameState;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class AirfieldSelectionRepairTests
    {
        private static readonly Dictionary<string, MapData> Maps = new Dictionary<string, MapData>();
        private readonly Dictionary<FieldInfo, object> _saved = new Dictionary<FieldInfo, object>();
        private Func<float> _previousTime;

        public static MapData LookupMap(string name) => name != null && Maps.TryGetValue(name, out var map) ? map : null;

        [SetUp]
        public void SetUp()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("AirfieldSelectionRepair"));
            _previousTime = LobbyManager.TimeProvider;
            LobbyManager.TimeProvider = () => 0;
            // Supply only metadata, never instantiate Unity objects or touch installed game data.
            SaveAndSet(typeof(MapHelper), "_initialized", true);
            SaveAndSet(typeof(MapHelper), "_getByNameMethod", typeof(AirfieldSelectionRepairTests).GetMethod(nameof(LookupMap)));
            SaveAndSet(typeof(MapHelper), "_mapAirfieldsField", typeof(MapData).GetField("Airfields"));
            SaveAndSet(typeof(MapHelper), "_mapDefaultAirfieldField", typeof(MapData).GetField("DefaultAirfield"));
            SaveAndSet(typeof(MapHelper), "_strategicNameField", typeof(StrategicData).GetField("Name"));
            SaveAndSet(typeof(MapHelper), "_strategicDisplayNameField", typeof(StrategicData).GetField("DisplayName"));
            foreach (string field in new[] { "_cachedAirfields", "_cachedAirfieldNames", "_lastCacheTime", "_cacheMap", "_cacheMapName", "_cacheSceneRevision" })
                SaveAndSet(typeof(AirfieldHelper), field, Field(typeof(AirfieldHelper), field).GetValue(null));
            Field(typeof(AirfieldHelper), "_cachedAirfields").SetValue(null, new Dictionary<string, object>());
            AirfieldHelper.ClearCache();
            Maps.Clear();
            Maps["ActionIsland2"] = Map("NazrinAirfield", "ToramaruAirfield", "SandIslandBase", "NazrinAirfield", "Expeditionary");
            Maps["ActionIsland2"].Airfields.Single(a => a.Name == "ToramaruAirfield").DisplayName = "Toramaru Airbase";
            Maps["OldMap"] = Map("Toramaru", "Toramaru", "SandIslandBase");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var item in _saved) item.Key.SetValue(null, item.Value);
            _saved.Clear(); Maps.Clear();
            LobbyManager.TimeProvider = _previousTime;
        }

        [TestCase("ToramaruAirfield", "ToramaruAirfield")]
        [TestCase("Toramaru Airbase", "ToramaruAirfield")]
        [TestCase("sand_island-base", "SandIslandBase")]
        [TestCase("Toramaru", "NazrinAirfield")]
        [TestCase("OldMapBase", "NazrinAirfield")]
        [TestCase(null, "NazrinAirfield")]
        public void MapSelection_PreservesValidKeysAndLabels_AndReplacesOldMissionNames(string selected, string expected)
        {
            Assert.AreEqual(expected, MapHelper.ResolveAirfieldSelection("ActionIsland2", selected));
        }

        [Test]
        public void MissingMetadataDefault_UsesSameFallbackRegardlessOfDataIterationOrder()
        {
            Maps["ActionIsland2"].DefaultAirfield = "";
            string first = MapHelper.ResolveAirfieldSelection("ActionIsland2", "Toramaru");
            Maps["ActionIsland2"].Airfields.Reverse();
            Assert.AreEqual("Expeditionary", first);
            Assert.AreEqual(first, MapHelper.ResolveAirfieldSelection("ActionIsland2", "Toramaru"));
        }

        [Test]
        public void MapTransition_CorrectsOldChoice_AndKeepsOtherPilotsValidSeparateBases()
        {
            using (var scene = new LobbyScenario(true))
            {
                scene.Session.MapName = "OldMap";
                scene.Session.GetPlayer(1).SelectedAirfield = "Toramaru";
                var client = scene.Session.GetPlayer(2);
                client.SelectedAirfield = "SandIslandBase"; client.IsReady = true;
                scene.Lobby.SetMap("ActionIsland2");
                Assert.AreEqual("NazrinAirfield", scene.Session.GetPlayer(1).SelectedAirfield);
                Assert.AreEqual("SandIslandBase", client.SelectedAirfield);
                Assert.IsFalse(client.IsReady);
                Assert.AreEqual(0, client.LifeId);
            }
        }

        [Test]
        public void LeavingCampaign_ValidatesMissionHomeBaseAgainstDogfightMap()
        {
            using (var scene = new LobbyScenario(true))
            {
                scene.Session.GameMode = Core.MultiplayerGameMode.CampaignPvE;
                scene.Session.GetPlayer(1).SelectedAirfield = "Toramaru";
                scene.Session.GetPlayer(2).SelectedAirfield = "SandIslandBase";
                scene.Lobby.SetGameMode(Core.MultiplayerGameMode.TeamDogfight);
                Assert.AreEqual("NazrinAirfield", scene.Session.GetPlayer(1).SelectedAirfield);
                Assert.AreEqual("SandIslandBase", scene.Session.GetPlayer(2).SelectedAirfield);
            }
        }

        [Test]
        public void StartFromRestoredLobby_CorrectsStaleChoiceBeforeLoading_AndRequiresFreshReadiness()
        {
            using (var scene = new LobbyScenario(true))
            {
                scene.Session.GetPlayer(1).SelectedAirfield = "SandIslandBase";
                var client = scene.Session.GetPlayer(2);
                client.SelectedAirfield = "Toramaru"; client.IsReady = true;
                scene.Lobby.StartGame();
                Assert.AreEqual("NazrinAirfield", client.SelectedAirfield);
                Assert.IsFalse(client.IsReady);
                Assert.AreEqual(GameState.HostingLobby, scene.Session.StateMachine.CurrentState);
                client.IsReady = true;
                scene.Lobby.StartGame();
                Assert.AreEqual(GameState.Loading, scene.Session.StateMachine.CurrentState);
                Assert.AreEqual(0, client.LifeId, "Selection repair must not issue aircraft lives");
            }
        }

        [TestCase("Toramaru", "NazrinAirfield")]
        [TestCase("Toramaru Airbase", "ToramaruAirfield")]
        [TestCase("SandIslandBase", "SandIslandBase")]
        public void HostAcceptsOnlyCurrentMapChoices_AndDoesNotFlattenDifferentPlayersBases(string requested, string expected)
        {
            using (var scene = new LobbyScenario(true))
            {
                scene.Session.GetPlayer(1).SelectedAirfield = "Expeditionary";
                scene.Router.Route(2, PacketSerializer.Serialize(PacketType.LobbyAirfieldSelect,
                    PacketSerializer.SerializeLobbyAirfieldSelect(new LobbyAirfieldSelectPacket { PeerId = 2, AirfieldName = requested })));
                Assert.AreEqual(expected, scene.Session.GetPlayer(2).SelectedAirfield);
                Assert.AreEqual("Expeditionary", scene.Session.GetPlayer(1).SelectedAirfield);
            }
        }

        [Test]
        public void HostRosterAirfieldCorrection_IsAppliedEvenWhileAircraftOrLoadoutEditIsPending()
        {
            using (var scene = new LobbyScenario(false))
            {
                var local = scene.Session.GetLocalPlayer();
                local.SelectedAircraft = "Su-25 VVS"; local.SelectedLoadout = "Strike";
                local.SelectedAirfield = "Toramaru";
                scene.Router.Route(1, PacketSerializer.Serialize(PacketType.LobbyState,
                    PacketSerializer.SerializeLobbyState(new LobbyStatePacket {
                        Revision = 1, MapName = "ActionIsland2", GameMode = Protocol.MultiplayerGameMode.FreeForAllDogfight,
                        Players = new[] {
                            new LobbyPlayerInfo { PeerId = 1, IsHost = true, SelectedAirfield = "SandIslandBase" },
                            new LobbyPlayerInfo { PeerId = 2, SelectedAircraft = "AV8B", SelectedLoadout = "Clean", SelectedAirfield = "NazrinAirfield" }
                        }
                    })));
                Assert.AreEqual("NazrinAirfield", local.SelectedAirfield);
                Assert.AreEqual("Su-25 VVS", local.SelectedAircraft);
                Assert.AreEqual("Strike", local.SelectedLoadout);
                Assert.AreEqual("SandIslandBase", scene.Session.GetPlayer(1).SelectedAirfield);
            }
        }

        [Test]
        public void CampaignMissionHomeBase_IsNotReplacedWithGenericMapDefault()
        {
            using (var scene = new LobbyScenario(true))
            {
                scene.Session.GameMode = Core.MultiplayerGameMode.CampaignPvE;
                scene.Session.GetPlayer(1).SelectedAirfield = "MissionHome";
                scene.Lobby.PublishLobbyState();
                Assert.AreEqual("MissionHome", scene.Session.GetPlayer(1).SelectedAirfield);
            }
        }

        [TestCase(0), TestCase(1), TestCase(2), TestCase(3)]
        public void CacheCannotCrossMapOrSceneLifetime(int change)
        {
            var map = new object();
            AirfieldHelper.UpdateCacheScope(map, "OldMap", 1);
            var cache = (Dictionary<string, object>)Field(typeof(AirfieldHelper), "_cachedAirfields").GetValue(null);
            cache["Toramaru"] = new object();
            Field(typeof(AirfieldHelper), "_cachedAirfieldNames").SetValue(null, new[] { "Toramaru" });
            AirfieldHelper.UpdateCacheScope(map, "OldMap", 1);
            Assert.AreEqual(1, cache.Count, "The same scene can reuse its cache");
            AirfieldHelper.UpdateCacheScope(change == 0 ? new object() : change == 3 ? null : map,
                change == 1 ? "ActionIsland2" : change == 3 ? null : "OldMap", change == 2 ? 2 : 1);
            Assert.IsEmpty(cache);
            Assert.IsEmpty((string[])Field(typeof(AirfieldHelper), "_cachedAirfieldNames").GetValue(null));
        }

        private sealed class Candidate
        {
            internal string Name, Display, Path;
            internal Vector3 Position;
        }

        [Test]
        public void NativeFallbackAndExactLookup_AgreeWithReversedIterationOrder_WithoutAliasingMissingName()
        {
            var first = new Candidate { Name = "IshigakiAirfield", Display = "Ishigaki Airfield", Path = "Map/Base", Position = new Vector3(8, 0, 0) };
            var duplicate = new Candidate { Name = "IshigakiAirfield", Display = "Ishigaki Airfield", Path = "Map/Base", Position = new Vector3(2, 0, 0) };
            var otherBase = new Candidate { Name = "SandIslandBase", Display = "Sand Island Airbase", Path = "Map/South" };
            var host = AirfieldHelper.OrderAirfields(new[] { first, otherBase, duplicate }, c => c.Name, c => c.Path, c => c.Position);
            var client = AirfieldHelper.OrderAirfields(new[] { duplicate, otherBase, first }, c => c.Name, c => c.Path, c => c.Position);
            CollectionAssert.AreEqual(host, client);
            Assert.AreSame(duplicate, host[0], "Fallback must choose the same native object on each peer");
            Assert.IsNull(AirfieldHelper.FindNamedAirfield(host, "Toramaru", c => c.Name, c => c.Display));
            Assert.IsNull(AirfieldHelper.FindNamedAirfield(client, "Toramaru", c => c.Name, c => c.Display));
            Assert.IsNull(AirfieldHelper.FindNamedAirfield(host, "___", c => c.Name, c => null));
            Assert.AreSame(otherBase, AirfieldHelper.FindNamedAirfield(host, "Sand Island Airbase", c => c.Name, c => c.Display));
            Assert.AreSame(otherBase, AirfieldHelper.FindNamedAirfield(client, "sand_island-base", c => c.Name, c => c.Display));
            Func<Candidate[], string, Candidate> resolve = (candidates, requested) => SpawnManager.ResolveDogfightAirfield(
                requested, MapHelper.ResolveAirfieldSelection("ActionIsland2", requested),
                MapHelper.GetDefaultAirfieldName("ActionIsland2"),
                key => AirfieldHelper.FindNamedAirfield(candidates, key, c => c.Name, c => c.Display),
                () => candidates[0]);
            Assert.AreSame(duplicate, resolve(host, "Toramaru"));
            Assert.AreSame(duplicate, resolve(client, "Toramaru"));
            Assert.AreSame(otherBase, resolve(host, "SandIslandBase"));
            Assert.AreSame(otherBase, resolve(client, "SandIslandBase"));
            Assert.IsNull(AirfieldHelper.FindNamedAirfield(host, "Toramaru", c => c.Name, c => c.Display),
                "Recovery must not cache the missing name as an alias");
        }

        [Test]
        public void SpawnSlotsGroupActualResolvedBases_KeepSeparateBases_AndIgnoreRosterIterationOrder()
        {
            var players = new[] {
                new PlayerInfo { PeerId = 4, SelectedAirfield = "Toramaru" },
                new PlayerInfo { PeerId = 1, SelectedAirfield = "NazrinAirfield" },
                new PlayerInfo { PeerId = 2, SelectedAirfield = "SandIslandBase" },
                new PlayerInfo { PeerId = 3, SelectedAirfield = "NazrinAirfield" }
            };
            Func<string, string> resolve = name => MapHelper.ResolveAirfieldSelection("ActionIsland2", name);
            CollectionAssert.AreEqual(new ulong[] { 1, 3, 4 }, SpawnManager.GetSpawnPeerIdsForAirfield(players, "NazrinAirfield", resolve));
            CollectionAssert.AreEqual(new ulong[] { 1, 3, 4 }, SpawnManager.GetSpawnPeerIdsForAirfield(players.Reverse(), "Toramaru", resolve));
            CollectionAssert.AreEqual(new ulong[] { 2 }, SpawnManager.GetSpawnPeerIdsForAirfield(players, "SandIslandBase", resolve));
        }

        private static MapData Map(string defaultAirfield, params string[] airfields) => new MapData {
            DefaultAirfield = defaultAirfield,
            Airfields = airfields.Select(name => new StrategicData { Name = name, DisplayName = name }).ToList()
        };

        private static FieldInfo Field(Type type, string name) => type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
        private void SaveAndSet(Type type, string name, object value)
        {
            var field = Field(type, name); _saved.Add(field, field.GetValue(null)); field.SetValue(null, value);
        }

        private sealed class LobbyScenario : IDisposable
        {
            internal readonly GameSession Session;
            internal readonly PacketRouter Router = new PacketRouter();
            internal readonly ConnectionManager Connection;
            internal readonly LobbyManager Lobby;

            internal LobbyScenario(bool host)
            {
                Session = new GameSession(host) { LocalPeerId = host ? 1UL : 2UL, MapName = "ActionIsland2" };
                Session.StateMachine.TryTransition(host ? GameState.HostingLobby : GameState.ClientLobby);
                var pilot = Session.AddPlayer(1, "Host"); pilot.IsModsVerified = true;
                pilot = Session.AddPlayer(2, "Client"); pilot.IsModsVerified = true;
                Connection = new ConnectionManager(new FakeNetworkHarness().CreateTransport(Session.LocalPeerId, host));
                Lobby = new LobbyManager(Session, Connection, Router);
            }

            public void Dispose() { Lobby.Dispose(); Connection.Dispose(); Session.Dispose(); }
        }
    }
}
