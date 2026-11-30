using System;
using System.Linq;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    public class AmmoBeltAuthorityTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);
        private static GameSession Host()
        {
            var host = new GameSession(true) { SessionId = Scope.Session, MatchId = Scope.Match, LocalPeerId = 1 };
            host.AddPlayer(2, "Owner"); host.BeginPlayerLife(2);
            host.StateMachine.TryTransition(GameState.HostingLobby); host.StateMachine.TryTransition(GameState.Loading);
            host.StateMachine.TryTransition(GameState.Spawning); host.StateMachine.TryTransition(GameState.InGame);
            return host;
        }
        private static WorldInput Rearm(uint sequence, uint epoch = 1) => new WorldInput {
            Scope = Scope, Life = 1, LoadoutEpoch = epoch, Sequence = sequence, Kind = WorldInputKind.Rearm, HostTime = 10,
            Payload = new AmmoBeltRearmRequest { BeltOnly = true, Loadout = "Clean", Belt = "Mixed" }.Serialize() };
        private static WorldActorState Actor(uint epoch, int cursor) => new WorldActorState {
            Motion = new AircraftStatePacket { PlayerId = 2, RotW = 1 }, Alive = true, Loadout = "Clean", LoadoutEpoch = epoch,
            AmmoBelt = "Mixed", AmmoBeltCursor = cursor, GunAmmo = 37, BeltOnlyEpoch = true };

        [Test]
        public void BeltOnlyRearmUsesExistingEpochGateAndInvalidatesOldShotsAndDuplicateSelections()
        {
            using (var host = Host())
            {
                var gate = new WorldInputGate(host, Scope);
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, Rearm(1), 10));
                Assert.AreEqual(WorldInputRejection.Duplicate, gate.Accept(2, Rearm(1), 10));
                host.GetPlayer(2).LoadoutEpoch = 2; // Authoritative successful rearm advances the existing epoch.
                Assert.AreEqual(WorldInputRejection.Loadout, gate.Accept(2, Rearm(2), 10));
                var shot = Rearm(1); shot.Kind = WorldInputKind.GunShot;
                Assert.AreEqual(WorldInputRejection.Loadout, gate.Accept(2, shot, 10));
                shot.LoadoutEpoch = 2;
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, shot, 10));
                gate.Complete(2, shot, 10, true); // The real channel completes the handler before allowing rearm.
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, Rearm(2, 2), 10));
            }
        }

        [Test]
        public void OldSessionMatchLifeAndForgedOwnerCannotSelectABelt()
        {
            using (var host = Host())
            {
                var gate = new WorldInputGate(host, Scope);
                var input = Rearm(1); input.Scope = new WorldScope(41, 7);
                Assert.AreEqual(WorldInputRejection.Scope, gate.Accept(2, input, 10));
                input.Scope = new WorldScope(42, 6);
                Assert.AreEqual(WorldInputRejection.Scope, gate.Accept(2, input, 10));
                input.Scope = Scope;
                Assert.AreEqual(WorldInputRejection.Time, gate.Accept(2, input, 12));
                Assert.AreEqual(WorldInputRejection.Life, gate.Accept(99, input, 10));
                host.BeginPlayerLife(2);
                Assert.AreEqual(WorldInputRejection.Life, gate.Accept(2, input, 10));
                input.Life = host.GetPlayer(2).LifeId;
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, input, 10));
            }
        }

        [Test]
        public void LostIntermediateCursorAndDelayedOldEpochSnapshotRecoverFromNewestActor()
        {
            var host = new ReplicatedWorld(true, Scope);
            var client = new ReplicatedWorld(false, Scope);
            var before = host.Create(WorldObjectKind.Aircraft, 2, 1, "AV8B", Actor(1, 1).Serialize());
            Assert.IsTrue(client.Accept(before));
            host.Update(before.Id, Actor(1, 2).Serialize()); // Deliberately lost.
            var latest = host.Update(before.Id, Actor(2, 3).Serialize());
            Assert.IsTrue(client.Accept(latest));
            Assert.IsFalse(client.Accept(before));
            var restored = WorldActorState.Deserialize(client.Objects[before.Id].Payload);
            Assert.AreEqual(2, restored.LoadoutEpoch); Assert.AreEqual(3, restored.AmmoBeltCursor);
            Assert.AreEqual(37, restored.GunAmmo); Assert.IsTrue(restored.BeltOnlyEpoch);
            client.Reset(new WorldScope(42, 8));
            Assert.IsFalse(client.Accept(latest));
        }

        [Test]
        public void RequestsCarryIdentityOnlyAndRejectTruncationTrailingCursorAndHostileLengths()
        {
            var valid = new AmmoBeltRearmRequest { BeltOnly = true, Loadout = "Clean", Belt = "Mixed" }.Serialize();
            for (int length = 0; length < valid.Length; length++)
                Assert.IsNull(AmmoBeltRearmRequest.Deserialize(valid.Take(length).ToArray()), "byte " + length);
            Assert.IsNull(AmmoBeltRearmRequest.Deserialize(valid.Concat(BitConverter.GetBytes(3)).ToArray()));
            Assert.IsNull(AmmoBeltRearmRequest.Deserialize(new byte[] { 1, 255, 255, 255, 255, 15 }));
            var forged = (byte[])valid.Clone(); forged[0] = 2;
            Assert.IsNull(AmmoBeltRearmRequest.Deserialize(forged));
            var decoded = AmmoBeltRearmRequest.Deserialize(valid);
            Assert.IsTrue(decoded.BeltOnly); Assert.AreEqual("Mixed", decoded.Belt);
            Assert.IsFalse(AmmoBeltRearmRequest.Deserialize(new AmmoBeltRearmRequest { Loadout = "Clean", Belt = "Mixed" }.Serialize()).BeltOnly);
            Assert.IsNull(AmmoBeltRearmRequest.Deserialize(new AmmoBeltRearmRequest { Loadout = "Clean", Belt = new string('x', 257) }.Serialize()));
            Assert.IsNull(AmmoBeltRearmRequest.Deserialize(new AmmoBeltRearmRequest { BeltOnly = true, Loadout = "Clean", Belt = "" }.Serialize()));
        }

        [Test]
        public void FirstPoseCarriesSelectionButCannotSmuggleAProgressionCursor()
        {
            var valid = AmmoBeltAircraftRequest.Serialize(new AircraftStatePacket { PlayerId = 2, RotW = 1 }, "Mixed");
            Assert.IsTrue(AmmoBeltAircraftRequest.TryDeserialize(valid, out var pose, out var belt));
            Assert.AreEqual(2, pose.PlayerId); Assert.AreEqual("Mixed", belt);
            for (int length = 0; length < valid.Length; length++)
                Assert.IsFalse(AmmoBeltAircraftRequest.TryDeserialize(valid.Take(length).ToArray(), out _, out _), "byte " + length);
            Assert.IsFalse(AmmoBeltAircraftRequest.TryDeserialize(valid.Concat(BitConverter.GetBytes(3)).ToArray(), out _, out _));
            Assert.IsFalse(AmmoBeltAircraftRequest.TryDeserialize(AmmoBeltAircraftRequest.Serialize(pose, new string('x', 257)), out _, out _));
        }

        [Test]
        public void ActorPayloadRejectsTruncationOversizedBeltsAndImpossibleWireCursors()
        {
            var actor = Actor(3, 2); var valid = actor.Serialize();
            for (int length = 0; length < valid.Length; length++)
                Assert.IsNull(WorldActorState.Deserialize(valid.Take(length).ToArray()), "byte " + length);
            Assert.IsNull(WorldActorState.Deserialize(valid.Concat(new byte[] { 0 }).ToArray()));
            foreach (int invalid in new[] { -2, -1, 65536, int.MaxValue })
            { actor.AmmoBeltCursor = invalid; Assert.IsNull(WorldActorState.Deserialize(actor.Serialize())); }
            actor.AmmoBeltCursor = 0; actor.AmmoBelt = new string('x', 257);
            Assert.IsNull(WorldActorState.Deserialize(actor.Serialize()));
        }
    }
}
