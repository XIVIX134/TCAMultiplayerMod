using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;
using Team = TCAMultiplayer.Core.MultiplayerTeam;
using Mode = TCAMultiplayer.Core.MultiplayerGameMode;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class ConcurrentSessionStressTests
    {
        public static IEnumerable<TestCaseData> Cases()
        {
            foreach (int capacity in new[] { 2, 4, 8 })
                foreach (int seed in new[] { 1, 5, 17, 31, 59, 83, 127, 251, 503, 997, 2026, 25143 })
                    yield return new TestCaseData(capacity, seed).SetName($"ConcurrentEntry_Capacity{capacity}_Seed{seed}");
        }

        private sealed class Node : IDisposable
        {
            internal readonly ConnectionManager Connection;
            internal readonly Rig Rig;
            internal LobbyManager Lobby;
            internal bool NativeReady = true, Baseline, LoadPending;
            internal int Entries;
            internal ulong Peer => Connection.Session?.LocalPeerId ?? 0;
            internal Node(Rig rig, ulong wire = 0)
            {
                Rig = rig; Connection = new ConnectionManager(rig.Network.CreateClient(wire));
                Connection.OnSessionCreated += session => {
                    Lobby = new LobbyManager(session, Connection, Connection.Router);
                    Lobby.OnGameStarting += _ => { Baseline = false; LoadPending = true; };
                    Lobby.AcceptJoinBaseline = bytes => {
                        var inventory = WorldCodec.ReadInventory(bytes);
                        Assert.IsNotNull(inventory);
                        Assert.AreEqual(new WorldScope(session.SessionId, session.MatchId), inventory.Scope);
                        Baseline = true;
                    };
                    Lobby.JoinBaselineApplied = () => Baseline && NativeReady;
                    Lobby.OnAllPlayersLoaded += () => {
                        Entries++;
                        rig.Host.Session.GetPlayer(session.LocalPeerId).AwaitingFirstAircraft = false;
                        Assert.IsTrue(session.StateMachine.TryTransition(GameState.InGame));
                    };
                };
                Connection.OnSessionEnded += () => Lobby?.Dispose();
            }
            internal void Step()
            {
                Connection.Update(.02f);
                if (!Connection.HasSession) return;
                if (LoadPending && Connection.Session.StateMachine.CurrentState == GameState.Loading)
                { LoadPending = false; Lobby.SendLoadingComplete(Connection.Session.MatchId); }
                Lobby.Update();
            }
            public void Dispose() { Lobby?.Dispose(); Connection.Dispose(); }
        }

        private sealed class Rig : IDisposable
        {
            internal readonly FakeNetworkHarness Network;
            internal readonly ConnectionManager Host;
            internal readonly LobbyManager Lobby;
            internal readonly List<Node> Clients = new List<Node>();
            internal Rig(int capacity, int seed)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("ConcurrentSessionTests"));
                Network = new FakeNetworkHarness(new PacketChaosSettings { Seed = seed,
                    LossRate = .12, DuplicateRate = .18, MinimumLatencySeconds = .015,
                    MaximumLatencySeconds = .09, ReorderWindowSeconds = .07 });
                LobbyManager.TimeProvider = () => (float)Network.Clock.TimeSeconds;
                Host = new ConnectionManager(Network.CreateHost()); Host.HostSession("Host", 7996);
                Host.Session.MaxPlayersTotal = capacity; Host.Session.MatchId = 1;
                Host.Session.GameMode = Mode.TeamDogfight; Host.Session.GetPlayer(1).Team = Team.Team1;
                foreach (var phase in new[] { GameState.Loading, GameState.Spawning, GameState.InGame }) Host.Session.StateMachine.TryTransition(phase);
                Host.Session.BeginPlayerLife(1); Host.Session.GetPlayer(1).ParticipatedMatch = 1;
                Lobby = new LobbyManager(Host.Session, Host, Host.Router);
                uint sequence = 0;
                Lobby.CaptureJoinBaseline = _ => WorldCodec.Inventory(new WorldInventory {
                    Scope = new WorldScope(Host.Session.SessionId, 1), Sequence = ++sequence,
                    Objects = Array.Empty<WorldVersion>() });
                for (int i = 0; i < capacity - 1; i++) AddClient();
                Until(() => Clients.All(n => n.Peer > 1 && n.Connection.Session.SessionId == Host.Session.SessionId), "admission");
                VerifyClients();
            }
            internal Node AddClient()
            {
                var node = new Node(this); Clients.Add(node); node.Connection.JoinSession("fake", 7996); return node;
            }
            internal void VerifyClients()
            {
                foreach (var node in Clients.Where(n => n.Connection.HasSession && n.Peer > 1))
                {
                    var hostPlayer = Host.Session.GetPlayer(node.Peer);
                    if (hostPlayer == null) continue;
                    hostPlayer.IsModsVerified = true; hostPlayer.SelectedAircraft = "AV8B";
                    hostPlayer.SelectedLoadout = "Clean"; hostPlayer.SelectedAirfield = "Base";
                    if (hostPlayer.Team == Team.None) hostPlayer.Team = node.Peer % 2 == 0 ? Team.Team1 : Team.Team2;
                    var local = node.Connection.Session.GetLocalPlayer();
                    local.IsModsVerified = true; local.SelectedAircraft = "AV8B";
                    local.SelectedLoadout = "Clean"; local.SelectedAirfield = "Base";
                }
                Lobby.PublishLobbyState(); Pump(160);
            }
            internal void Pump(int count)
            {
                for (int i = 0; i < count; i++) {
                    Network.AdvanceFrame(.02); Host.Update(.02f); Lobby.Update();
                    foreach (var node in Clients) node.Step();
                }
            }
            internal void Until(Func<bool> condition, string stage)
            {
                for (int i = 0; i < 1200; i++) { if (condition()) return; Pump(1); }
                Assert.Fail($"{stage} failed at fake time {Network.Clock.TimeSeconds}: " + string.Join(", ", Clients.Select(n =>
                    $"peer={n.Peer} state={n.Connection.Session?.StateMachine.CurrentState} progress={n.Connection.StatusMessage}")));
            }
            public void Dispose()
            {
                foreach (var node in Clients) node.Dispose();
                Lobby.Dispose(); Host.Dispose(); LobbyManager.TimeProvider = () => 0;
            }
        }

        [TestCaseSource(nameof(Cases))]
        public void ConcurrentEntryAtCapacity_SurvivesFaultsCancellationAndReturningConnection(int capacity, int seed)
        {
            using (var rig = new Rig(capacity, seed))
            {
                var blocked = rig.Clients.Last(); blocked.NativeReady = false;
                foreach (var node in rig.Clients) node.Lobby.JoinRunningMission();
                rig.Until(() => blocked.Connection.Session.StateMachine.CurrentState == GameState.CatchingUp
                    && blocked.Baseline && rig.Clients.Where(n => n != blocked).All(n => n.Entries == 1), "independent joins");
                Assert.AreEqual(0u, rig.Host.Session.GetPlayer(blocked.Peer).LifeId);
                blocked.Lobby.CancelMissionJoin();
                rig.Until(() => !rig.Host.Session.GetPlayer(blocked.Peer).IsLoaded, "cancel reaches host");
                blocked.NativeReady = true; blocked.Lobby.JoinRunningMission();
                rig.Until(() => rig.Clients.All(n => n.Entries == 1), "cancelled peer retries");
                Assert.AreEqual(capacity, rig.Host.Session.PlayerCount);
                Assert.AreEqual(capacity - 1, rig.Clients.Select(n => n.Peer).Distinct().Count());
                Assert.IsTrue(rig.Host.Session.Players.Values.All(p => p.LifeId == 1));

                var extra = rig.AddClient();
                rig.Until(() => !extra.Connection.HasSession, "full lobby rejection");
                StringAssert.Contains("full", extra.Connection.StatusMessage);
                rig.Host.Transport.DisconnectPeer(extra.Connection.Transport.LocalPeerId); rig.Pump(30);
                Assert.AreEqual(capacity, rig.Host.Session.PlayerCount);

                var returning = rig.Clients[0]; ulong peer = returning.Peer;
                var player = rig.Host.Session.GetPlayer(peer); player.Kills = 7; Team team = player.Team;
                ulong previousWire = returning.Connection.Transport.LocalPeerId;
                returning.Connection.Disconnect(); rig.Host.Transport.DisconnectPeer(previousWire);
                rig.Until(() => !player.IsConnected, "reservation");
                rig.Lobby.SetAllowMidSessionJoin(false);
                returning.Connection.SetTransport(rig.Network.CreateClient()); returning.Connection.Reconnect();
                rig.Until(() => returning.Peer == peer && returning.Connection.Session.IsReturningPlayer, "full capacity resume");
                rig.VerifyClients();
                returning.Lobby.JoinRunningMission();
                rig.Until(() => returning.Entries == 2, "return to mission");
                Assert.AreSame(player, rig.Host.Session.GetPlayer(peer));
                Assert.AreEqual(1u, player.LifeId); Assert.AreEqual(7, returning.Connection.Session.GetLocalPlayer().Kills);
                Assert.AreEqual(team, returning.Connection.Session.GetLocalPlayer().Team);
                Assert.AreEqual(GameState.InGame, rig.Host.Session.StateMachine.CurrentState);
                Assert.AreEqual(capacity, rig.Host.Session.PlayerCount);
            }
        }
    }
}
