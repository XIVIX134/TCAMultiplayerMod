using System;
using System.Collections;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;
using MultiplayerGameMode = TCAMultiplayer.Core.MultiplayerGameMode;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class ReturningAircraftLossContinuationTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static WorldRecord Aircraft(bool alive, uint version = 1, uint life = 9, WorldScope? scope = null)
            => new WorldRecord(scope ?? Scope, 12, version, WorldObjectKind.Aircraft, 2, life, "Su-25 VVS",
                new WorldActorState { Motion = new AircraftStatePacket { PlayerId = 2, RotW = 1 },
                    Alive = alive, LoadoutEpoch = 4, GunAmmo = 37, Flares = 11, Chaff = 6 }.Serialize());

        private static WorldRecord Damage(uint version = 1)
            => new WorldRecord(Scope, 13, version, WorldObjectKind.Damage, 2, 9, "Su-25 VVS",
                new WorldDamageState { Actor = 12, Parts = new[] {
                    new WorldDamageState.Part { Key = "Hull#0", Hp = version == 1 ? 695 : 0, Destroyed = version != 1 }
                } }.Serialize());

        private static void Set(object owner, string name, object value)
            => owner.GetType().GetField(name, Private).SetValue(owner, value);

        private sealed class Return : IDisposable
        {
            internal readonly GameSession Session;
            internal readonly ConnectionManager Connection;
            internal readonly WorldSyncChannel States;
            internal readonly NativeWorldReplication Adapter;
            internal readonly SpawnManager Spawn;
            internal readonly ScoreTracker Scores;
            internal readonly Action<uint> ConfirmLoss;
            internal int Losses, ControlsAttached, ScoreLossConfirmations;

            internal Return(bool inFlight = false, bool knownActor = true)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("ReturningAircraftLoss"));
                Session = new GameSession(false) { SessionId = Scope.Session, MatchId = Scope.Match, LocalPeerId = 2 };
                Session.AddPlayer(1, "Host");
                var pilot = Session.AddPlayer(2, "Returning pilot");
                pilot.LifeId = 9; pilot.LoadoutEpoch = 4; pilot.IsAlive = true;
                pilot.AwaitingFirstAircraft = false; pilot.ParticipatedMatch = Scope.Match;
                pilot.Kills = 3; pilot.Deaths = 5; pilot.Assists = 2;
                Session.RestoreAircraftOnJoin = !inFlight;
                foreach (var phase in new[] { GameState.ClientLobby, GameState.Loading, GameState.Spawning })
                    Assert.IsTrue(Session.StateMachine.TryTransition(phase));
                if (inFlight) Assert.IsTrue(Session.StateMachine.TryTransition(GameState.InGame));
                Connection = new ConnectionManager(new FakeNetworkHarness().CreateClient(2));
                States = new WorldSyncChannel(Session, Connection, Scope);
                Scores = new ScoreTracker(Session, Connection.Router, () => 1);

                // Real world-channel receipt, adapter removal, Plugin's managed
                // loss decision and SpawnManager cleanup. Native construction and
                // Plugin/RespawnManager's Unity loading-screen/time/UI wrappers
                // are replaced at the same managed completion boundary below.
                Adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                Set(Adapter, "_session", Session); Set(Adapter, "_states", States);
                foreach (var field in new[] { "_views", "_targets", "_damageBodies" })
                    Set(Adapter, field, Activator.CreateInstance(typeof(NativeWorldReplication).GetField(field, Private).FieldType));
                Set(Adapter, "_viewSchedule", new NativeViewSchedule());
                States.World.Changed += (Action<WorldRecord>)Delegate.CreateDelegate(typeof(Action<WorldRecord>), Adapter,
                    typeof(NativeWorldReplication).GetMethod("OnRecord", Private));
                States.World.Removed += (Action<ulong>)Delegate.CreateDelegate(typeof(Action<ulong>), Adapter,
                    typeof(NativeWorldReplication).GetMethod("OnRemoved", Private));
                Spawn = (SpawnManager)FormatterServices.GetUninitializedObject(typeof(SpawnManager));
                Set(Spawn, "_session", Session);
                Action resumeDeath = () => { Losses++; Assert.IsTrue(Session.StateMachine.TryTransition(GameState.Respawning)); };
                Spawn.OnPlayerDied += () => {
                    // RespawnManager ignores native destruction while Spawning.
                    if (Session.StateMachine.CurrentState == GameState.InGame) resumeDeath();
                };
                ConfirmLoss = life => PluginRunner.CompleteCanonicalLocalAircraftLoss(Session, Session, life,
                    endedLife => Spawn.ConfirmLocalAircraftLoss(endedLife), resumeDeath);
                Adapter.LocalAircraftLossConfirmed += ConfirmLoss;
                // ScoreTracker still validates and deduplicates actual packets.
                // Route its local-victim events into the same production decision
                // as actor/removal/restore loss. An uninitialized MonoBehaviour
                // cannot supply the native loading-screen/RespawnManager wrapper.
                Action<ulong, uint> scoreLoss = (victim, life) => {
                    if (victim != Session.LocalPeerId) return;
                    Assert.AreEqual(Session.GetLocalPlayer().LifeId, life);
                    ScoreLossConfirmations++;
                    ConfirmLoss(life);
                };
                Scores.OnKillConfirmed += packet => scoreLoss(packet.VictimId, packet.DeathSequence);
                Scores.OnDeathConfirmed += packet => scoreLoss(packet.VictimId, packet.DeathSequence);
                if (knownActor) { Receive(Aircraft(true)); Receive(Damage()); }
            }

            internal void Receive(WorldRecord record) => Connection.Router.Route(1, WorldCodec.Record(record));
            internal void Score(bool ejection = false, ulong killer = 1)
            {
                var score = new ScoreEventPacket { SessionId = Scope.Session, MatchId = Scope.Match,
                    VictimId = 2, KillerId = ejection ? 0UL : killer, LifeId = 9,
                    WeaponName = ejection ? "Ejection" : "Gun", Reason = ejection ? DeathReportPacket.ReasonEjected : "weapon" };
                Connection.Router.Route(1, PacketSerializer.Serialize(PacketType.ScoreEvent, PacketSerializer.SerializeScoreEvent(score)));
            }
            internal void Retire(bool inventory)
            {
                Connection.Router.Route(1, inventory ? WorldCodec.Inventory(new WorldInventory {
                    Scope = Scope, Sequence = 1, HighWater = 13, Objects = Array.Empty<WorldVersion>() }) : WorldCodec.Remove(Scope, 12));
            }
            internal void ApplyTerminalActor()
            {
                Receive(Aircraft(false, 2));
                var views = (IDictionary)typeof(NativeWorldReplication).GetField("_views", Private).GetValue(Adapter);
                var view = views[12UL];
                Assert.IsTrue((bool)typeof(NativeWorldReplication).GetMethod("ApplyAircraft", Private).Invoke(Adapter, new[] { view }));
                // UpdateNativeViews stamps success even when the final damage has
                // not applied. Continuation must not depend on another actor apply.
                Set(view, "AppliedVersion", 2u);
            }
            internal bool Continue(WorldScope? capturedScope = null, uint capturedLife = 9, GameSession active = null)
                => PluginRunner.ContinueLocalAircraftSpawn(active ?? Session, Session, capturedScope ?? Scope, capturedLife, ConfirmLoss);
            internal void AttachIfAllowed()
            {
                if (!Continue()) return;
                ControlsAttached++;
                Assert.IsTrue(Session.StateMachine.TryTransition(GameState.InGame));
            }
            internal void AssertSameLifeAndScores()
            {
                var local = Session.GetLocalPlayer();
                Assert.AreEqual(9u, local.LifeId); Assert.AreEqual(4u, local.LoadoutEpoch);
                Assert.AreEqual(3, local.Kills); Assert.AreEqual(5, local.Deaths); Assert.AreEqual(2, local.Assists);
            }
            public void Dispose() { Scores.Dispose(); States.Dispose(); Connection.Dispose(); Session.Dispose(); }
        }

        [TestCase(false), TestCase(true)]
        public void DeathConsumedWhileWaitingForRestore_ContinuationCleansUpWithoutAttachingControls(bool scoreFirst)
        {
            using (var r = new Return())
            {
                Assert.IsTrue(r.Continue(), "the live return starts waiting for native damage restoration");
                if (scoreFirst) r.Score();
                r.ApplyTerminalActor();
                Assert.AreEqual(0, r.Losses, "Spawning does not run the InGame death callback from the adapter");
                Assert.IsFalse(r.Adapter.LocalAircraftRestored(), "an applied terminal actor cannot count as a restored live aircraft");
                r.AttachIfAllowed();
                r.AttachIfAllowed(); r.ConfirmLoss(9); r.Score();
                Assert.AreEqual(GameState.Respawning, r.Session.StateMachine.CurrentState);
                Assert.AreEqual(1, r.Losses); Assert.AreEqual(0, r.ControlsAttached);
                Assert.IsFalse(r.Session.RestoreAircraftOnJoin);
                r.AssertSameLifeAndScores();
            }
        }

        [Test]
        public void NativeCleanupAlreadyNotifiedDuringSpawning_ContinuationStillResumesDeathExactlyOnce()
        {
            using (var r = new Return())
            {
                r.Session.EndPlayerLife(2);
                typeof(SpawnManager).GetMethod("CompleteLocalAircraftLoss", Private).Invoke(r.Spawn, new object[] { null, 9u });
                Assert.AreEqual(0, r.Losses, "the native notification was ignored outside InGame");
                r.ApplyTerminalActor(); r.AttachIfAllowed(); r.ConfirmLoss(9); r.AttachIfAllowed();
                Assert.AreEqual(1, r.Losses); Assert.AreEqual(0, r.ControlsAttached);
                Assert.AreEqual(GameState.Respawning, r.Session.StateMachine.CurrentState);
                r.AssertSameLifeAndScores();
            }
        }

        [TestCase(false, 0), TestCase(false, 1), TestCase(false, 2), TestCase(false, 3)]
        [TestCase(true, 0), TestCase(true, 1), TestCase(true, 2), TestCase(true, 3)]
        public void RetirementAndScoreOrdering_UsesNormalLocalLossEvenWhenTerminalActorIsDiscarded(bool inventory, int order)
        {
            using (var r = new Return(inFlight: true))
            {
                if (order == 0 || order == 3) r.Score();
                if (order == 2 || order == 3) r.ApplyTerminalActor();
                r.Retire(inventory);
                r.Score(); r.Retire(inventory);
                r.Receive(Aircraft(false, 2)); r.Receive(Damage(2));
                Assert.IsTrue(r.States.World.IsRetired(12));
                Assert.IsFalse(r.States.World.Objects.ContainsKey(12), "late terminal state stays tombstoned");
                Assert.AreEqual(GameState.Respawning, r.Session.StateMachine.CurrentState);
                Assert.AreEqual(1, r.Losses); Assert.IsFalse(r.Session.GetLocalPlayer().IsAlive);
                r.AssertSameLifeAndScores();
            }
        }

        [TestCase(false), TestCase(true)]
        public void RetirementDuringRestore_ContinuationFinishesTheSameLoss(bool inventory)
        {
            using (var r = new Return())
            {
                r.Retire(inventory);
                Assert.AreEqual(0, r.Losses);
                r.AttachIfAllowed(); r.Receive(Aircraft(false, 2)); r.AttachIfAllowed();
                Assert.AreEqual(1, r.Losses); Assert.AreEqual(0, r.ControlsAttached);
                Assert.AreEqual(GameState.Respawning, r.Session.StateMachine.CurrentState);
                r.AssertSameLifeAndScores();
            }
        }

        [TestCase(false, false, false), TestCase(false, true, false), TestCase(true, false, false), TestCase(true, true, false)]
        [TestCase(false, false, true), TestCase(false, true, true), TestCase(true, false, true), TestCase(true, true, true)]
        public void NoPriorOwnerActor_ScopedScoreAndRetirementStillFinishLocalLoss(bool inventory, bool retireFirst, bool spawning)
        {
            using (var r = new Return(inFlight: !spawning, knownActor: false))
            {
                Assert.IsEmpty(r.States.World.Objects, "the native flight began from its host life grant");
                if (retireFirst) r.Retire(inventory);
                r.Score();
                if (!retireFirst) r.Retire(inventory);
                r.Score(); r.Receive(Aircraft(false, 2)); r.Receive(Damage(2));
                if (spawning) r.AttachIfAllowed();
                Assert.IsTrue(r.States.World.IsRetired(12));
                Assert.IsFalse(r.States.World.Objects.ContainsKey(12));
                Assert.AreEqual(GameState.Respawning, r.Session.StateMachine.CurrentState);
                Assert.AreEqual(1, r.Losses);
                Assert.AreEqual(1, r.ScoreLossConfirmations, "the matching score is delivered once despite duplicate packets");
                r.AssertSameLifeAndScores();
            }
        }

        [TestCase(false), TestCase(true)]
        public void LivingReturnPassesTheProductionEntryDecisionWithoutCreatingAnotherLife(bool campaign)
        {
            using (var r = new Return())
            {
                if (campaign) r.Session.GameMode = MultiplayerGameMode.CampaignPvE;
                Assert.IsTrue(r.Continue());
                r.AttachIfAllowed();
                Assert.AreEqual(GameState.InGame, r.Session.StateMachine.CurrentState);
                Assert.AreEqual(1, r.ControlsAttached); Assert.AreEqual(0, r.Losses);
                r.AssertSameLifeAndScores();
            }
        }

        [TestCase(false), TestCase(true)]
        public void OldRetirementCannotEndNewHostGrantedLife_AndOldContinuationCannotAttachIt(bool inventory)
        {
            using (var r = new Return())
            {
                Assert.IsTrue(r.Session.ApplyHostLife(2, 10));
                r.Retire(inventory); r.Receive(Aircraft(false, 2)); r.AttachIfAllowed();
                Assert.AreEqual(0, r.Losses); Assert.AreEqual(0, r.ControlsAttached);
                Assert.IsTrue(r.Session.GetLocalPlayer().IsAlive);
                Assert.AreEqual(10u, r.Session.GetLocalPlayer().LifeId);
                Assert.AreEqual(GameState.Spawning, r.Session.StateMachine.CurrentState);
            }
        }

        [TestCase(41UL, 7u), TestCase(42UL, 6u)]
        public void OldScopeCannotCompleteOrEndTheReturningAircraft(ulong session, uint match)
        {
            using (var r = new Return())
            {
                var old = new WorldScope(session, match);
                Assert.IsFalse(r.Continue(old));
                r.Receive(Aircraft(false, 2, scope: old));
                r.Connection.Router.Route(1, WorldCodec.Remove(old, 12));
                r.Connection.Router.Route(1, WorldCodec.Inventory(new WorldInventory {
                    Scope = old, Sequence = 1, HighWater = 13, Objects = Array.Empty<WorldVersion>() }));
                Assert.AreEqual(0, r.Losses); Assert.IsTrue(r.Session.GetLocalPlayer().IsAlive);
                Assert.IsTrue(r.Continue());
            }
        }

        [Test]
        public void ReplacedSessionOrMatchCannotResumeTheOldSpawn()
        {
            using (var r = new Return())
            using (var replacement = new GameSession(false))
            {
                Assert.IsFalse(r.Continue(active: replacement));
                r.Session.MatchId++;
                r.Retire(false); r.AttachIfAllowed();
                Assert.AreEqual(0, r.Losses); Assert.AreEqual(0, r.ControlsAttached);
                Assert.IsTrue(r.Session.GetLocalPlayer().IsAlive);
            }
        }

        [TestCase(false), TestCase(true)]
        public void CancelledEntryOrWorldResetDoesNotOpenLocalDeathFlow(bool reset)
        {
            using (var r = new Return())
            {
                if (reset) r.States.Reset(default);
                else { Assert.IsTrue(r.Session.StateMachine.TryTransition(GameState.ReturningToLobby)); r.Retire(false); }
                Assert.AreEqual(0, r.Losses); Assert.IsTrue(r.Session.GetLocalPlayer().IsAlive);
                if (!reset) Assert.IsFalse(r.Continue());
                r.AssertSameLifeAndScores();
            }
        }

        [TestCase(false), TestCase(true)]
        public void EjectionRetirementDoesNotCreatePilotDeathOrAnotherRespawn(bool inventory)
        {
            using (var r = new Return(inFlight: true))
            {
                r.Session.GameMode = MultiplayerGameMode.CampaignPvE;
                r.Score(ejection: true); r.Retire(inventory); r.Retire(inventory); r.Score(ejection: true);
                Assert.AreEqual(1, r.Losses); Assert.AreEqual(GameState.Respawning, r.Session.StateMachine.CurrentState);
                r.AssertSameLifeAndScores();
            }
        }

        [Test]
        public void LaterKillCreditForTheSameDeathDoesNotReopenLocalLossOrAddCanonicalTotals()
        {
            using (var r = new Return(inFlight: true, knownActor: false))
            {
                r.Score(killer: 0); r.Score(); r.Score();
                Assert.AreEqual(1, r.Losses); Assert.AreEqual(GameState.Respawning, r.Session.StateMachine.CurrentState);
                Assert.AreEqual(2, r.ScoreLossConfirmations, "uncredited death and later kill credit both reach the same loss decision");
                Assert.AreEqual(1, r.Scores.KillFeed.Count); Assert.IsTrue(r.Scores.KillFeed[0].HasKillCredit);
                r.AssertSameLifeAndScores();
            }
        }

        [TestCase(false), TestCase(true)]
        public void NormalEndSortieRetirementDoesNotReopenDeathFlow(bool inventory)
        {
            using (var r = new Return(inFlight: true))
            {
                r.Session.EndPlayerLife(2);
                Assert.IsTrue(r.Session.StateMachine.TryTransition(GameState.Respawning));
                r.Retire(inventory); r.Retire(inventory);
                Assert.AreEqual(0, r.Losses); Assert.AreEqual(GameState.Respawning, r.Session.StateMachine.CurrentState);
                r.AssertSameLifeAndScores();
            }
        }
    }
}
