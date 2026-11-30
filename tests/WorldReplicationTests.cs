using System;
using NUnit.Framework;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    public class WorldReplicationTests
    {
        private static readonly WorldScope Scope = new WorldScope(123, 4);

        [Test]
        public void MissedSpawnAndUpdates_InventoryRequestsTheCurrentRecord()
        {
            var host = new ReplicatedWorld(true, Scope);
            var client = new ReplicatedWorld(false, Scope);
            var spawn = host.Create(WorldObjectKind.Munition, 2, 7, "AIM82B", new byte[] { 1 });
            var latest = host.Update(spawn.Id, new byte[] { 9 });
            var missing = client.AcceptInventory(host.Inventory());
            CollectionAssert.AreEqual(new[] { spawn.Id }, missing);
            int materializations = 0;
            client.Changed += _ => materializations++;
            Assert.IsTrue(client.Accept(latest));
            Assert.IsFalse(client.Accept(spawn));
            Assert.IsFalse(client.Accept(latest));
            Assert.AreEqual(1, materializations);
            Assert.AreEqual(9, client.Objects[spawn.Id].Payload[0]);
            Assert.IsEmpty(client.AcceptInventory(host.Inventory()));
        }

        [Test]
        public void MissedDeath_CompleteInventoryRemovesGhostAndRejectsDelayedBirth()
        {
            var host = new ReplicatedWorld(true, Scope);
            var client = new ReplicatedWorld(false, Scope);
            var born = host.Create(WorldObjectKind.Countermeasure, 2, 1, "Flare", new byte[] { 1 });
            client.Accept(born);
            host.Remove(Scope, born.Id); // Simulate a terminal message lost before it reaches the client.
            int removed = 0;
            client.Removed += _ => removed++;
            client.AcceptInventory(host.Inventory());
            Assert.IsEmpty(client.Objects);
            Assert.AreEqual(1, removed);
            Assert.IsFalse(client.Accept(born), "An expired object must not return when a launch arrives late");
        }

        [Test]
        public void TerminalBeforeBirth_RemainsTerminalAcrossAnOlderInventory()
        {
            var host = new ReplicatedWorld(true, Scope);
            var client = new ReplicatedWorld(false, Scope);
            var born = host.Create(WorldObjectKind.Munition, 2, 1, "Mk20", new byte[] { 1 });
            var oldInventory = host.Inventory();
            host.Remove(Scope, born.Id);
            client.Remove(Scope, born.Id);
            Assert.IsEmpty(client.AcceptInventory(oldInventory));
            Assert.IsFalse(client.Accept(born));
            client.AcceptInventory(host.Inventory());
            Assert.IsFalse(client.Accept(born), "Retiring an old tombstone must not reopen its ID");
        }

        [Test]
        public void InventoryInFlight_DoesNotDeleteObjectsBornAfterItsHighWaterMark()
        {
            var host = new ReplicatedWorld(true, Scope);
            var client = new ReplicatedWorld(false, Scope);
            var oldInventory = host.Inventory();
            var newer = host.Create(WorldObjectKind.Vehicle, 1, 0, "M60A1", new byte[] { 3 });
            client.Accept(newer);
            client.AcceptInventory(oldInventory);
            Assert.AreEqual(1, client.Objects.Count);
            Assert.AreSame(newer, client.Objects[newer.Id]);
        }

        [Test]
        public void OlderInventoryAndUpdates_CannotUndoNewerAcceptedState()
        {
            var host = new ReplicatedWorld(true, Scope);
            var client = new ReplicatedWorld(false, Scope);
            var old = host.Create(WorldObjectKind.Damage, 2, 3, "Airframe", new byte[] { 100 });
            var inventory = host.Inventory();
            var damaged = host.Update(old.Id, new byte[] { 20 });
            client.Accept(damaged);
            Assert.IsEmpty(client.AcceptInventory(inventory));
            Assert.IsFalse(client.Accept(old));
            client.AcceptInventory(host.Inventory());
            Assert.IsEmpty(client.AcceptInventory(inventory));
            Assert.AreEqual(20, client.Objects[old.Id].Payload[0]);
        }

        [TestCase(123UL, 5u)]
        [TestCase(999UL, 4u)]
        public void PreviousMatchOrSession_CannotMutateReusedObjectId(ulong session, uint match)
        {
            var oldHost = new ReplicatedWorld(true, Scope);
            var old = oldHost.Create(WorldObjectKind.Aircraft, 2, 1, "AV8B", new byte[] { 7 });
            var nextScope = new WorldScope(session, match);
            var host = new ReplicatedWorld(true, nextScope);
            var current = host.Create(WorldObjectKind.Aircraft, 2, 1, "AV8B", new byte[] { 8 });
            var client = new ReplicatedWorld(false, Scope);
            client.Accept(old);
            client.Reset(nextScope);
            client.Accept(current);
            Assert.IsFalse(client.Accept(old));
            Assert.IsFalse(client.Remove(Scope, old.Id));
            Assert.IsEmpty(client.AcceptInventory(oldHost.Inventory()));
            Assert.AreEqual(8, client.Objects[current.Id].Payload[0]);
        }

        [Test]
        public void InvalidInventory_DoesNotPartiallyRemoveLiveObjects()
        {
            var host = new ReplicatedWorld(true, Scope);
            var client = new ReplicatedWorld(false, Scope);
            var existing = host.Create(WorldObjectKind.Aircraft, 2, 1, "AV8B", new byte[] { 1 });
            client.Accept(existing);
            var invalid = new WorldInventory
            {
                Scope = Scope, Sequence = 1, HighWater = 10,
                Objects = new[] { new WorldVersion(2, 1), new WorldVersion(2, 2) }
            };
            Assert.IsEmpty(client.AcceptInventory(invalid));
            Assert.AreEqual(1, client.Objects.Count);
            Assert.IsEmpty(client.AcceptInventory(host.Inventory()), "The invalid catalog must not consume its sequence");
            Assert.AreEqual(1, client.Objects.Count);
        }

        [Test]
        public void IdentityCannotChangeWithinAnObjectAndClientCannotPublish()
        {
            var host = new ReplicatedWorld(true, Scope);
            var client = new ReplicatedWorld(false, Scope);
            var record = host.Create(WorldObjectKind.Aircraft, 2, 1, "AV8B", new byte[] { 1 });
            client.Accept(record);
            var wrongLife = new WorldRecord(Scope, record.Id, 2, record.Kind, record.Owner, 2, record.Archetype, record.Payload);
            Assert.IsFalse(client.Accept(wrongLife));
            Assert.IsFalse(host.Accept(wrongLife));
            Assert.Throws<InvalidOperationException>(() => client.Create(WorldObjectKind.Aircraft, 2, 2, "AV8B", new byte[] { 1 }));
        }

        [Test]
        public void AllKindsShareOneIdAllocator_IndependentOfShooterSequences()
        {
            var host = new ReplicatedWorld(true, Scope);
            var a = host.Create(WorldObjectKind.Munition, 2, 1, "Mk20", new byte[0]);
            var child = host.Create(WorldObjectKind.Munition, 2, 1, "Mk20-child", new byte[0]);
            host.Remove(Scope, a.Id);
            var b = host.Create(WorldObjectKind.Bullet, 3, 1, "Cannon", new byte[0]);
            Assert.That(a.Id, Is.LessThan(child.Id));
            Assert.That(child.Id, Is.LessThan(b.Id));
            Assert.Throws<InvalidOperationException>(() => host.Update(a.Id, new byte[0]));
        }

        [Test]
        public void VersionWrap_PreservesNewestState()
        {
            var client = new ReplicatedWorld(false, Scope);
            var old = new WorldRecord(Scope, 1, uint.MaxValue, WorldObjectKind.Vehicle, 1, 0, "T72", new byte[] { 1 });
            var newer = new WorldRecord(Scope, 1, 1, old.Kind, old.Owner, old.Life, old.Archetype, new byte[] { 2 });
            Assert.IsTrue(client.Accept(old));
            Assert.IsTrue(client.Accept(newer));
            Assert.IsFalse(client.Accept(old));
            Assert.AreEqual(2, client.Objects[1].Payload[0]);
        }
    }
}
