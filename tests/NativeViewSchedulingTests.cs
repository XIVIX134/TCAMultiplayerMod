using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class NativeViewSchedulingTests
    {
        [Test]
        public void PersistentFailedMapRetriesCannotRejoinChangedActorQueue()
        {
            var schedule = new NativeViewSchedule();
            var batch = new List<ulong>();
            var checkedMap = new HashSet<ulong>();
            for (ulong id = 1; id <= 457; id++) schedule.Register(id);
            schedule.Register(458);
            for (int frame = 0; frame < 30; frame++)
            {
                for (ulong id = 1; id <= 201; id++) schedule.Pending(id, WorldObjectKind.MapChange);
                schedule.Changed(458, WorldObjectKind.Aircraft);
                schedule.Collect(batch);
                Assert.AreEqual(458, batch[0], "a new aircraft version must be checked before failed static retries");
                Assert.LessOrEqual(batch.Count, NativeViewSchedule.RegularBudget);
                foreach (ulong id in batch.Where(id => id <= 457)) checkedMap.Add(id);
            }
            Assert.AreEqual(457, checkedMap.Count, "unchanged map records still receive bounded audits");
        }

        [Test]
        public void ChangedDamageHasPriorityWithoutStarvingUnchangedMapAudits()
        {
            var schedule = new NativeViewSchedule();
            var batch = new List<ulong>();
            var checkedMap = new HashSet<ulong>();
            for (ulong id = 1; id <= 1023; id++) schedule.Register(id);
            for (ulong id = 1024; id < 1040; id++) schedule.Register(id);
            for (int frame = 0; frame < 70; frame++)
            {
                for (ulong id = 1024; id < 1040; id++) schedule.Changed(id, WorldObjectKind.Damage);
                schedule.Collect(batch);
                Assert.IsTrue(batch.Take(16).All(id => id >= 1024));
                Assert.LessOrEqual(batch.Count, NativeViewSchedule.RegularBudget + NativeViewSchedule.TransientBudget);
                foreach (ulong id in batch.Where(id => id <= 1023)) checkedMap.Add(id);
            }
            Assert.AreEqual(1023, checkedMap.Count);
        }

        [Test]
        public void RemovedObjectChurnCannotAccumulateQueuedTombstones()
        {
            var schedule = new NativeViewSchedule();
            for (ulong id = 1; id <= 50000; id++)
            { schedule.Register(id); schedule.Changed(id, WorldObjectKind.Bullet); schedule.Remove(id); }
            Assert.AreEqual(0, schedule.LiveCount);
            Assert.AreEqual(0, schedule.QueuedCount);
            schedule.Register(1);
            for (int i = 0; i < 10000; i++) schedule.Changed(1, WorldObjectKind.Aircraft);
            Assert.AreEqual(2, schedule.QueuedCount);
            schedule.Clear();
            Assert.AreEqual(0, schedule.QueuedCount);
        }

        [Test]
        public void NewBulletAndFlarePrecede1023PersistentCraters_InNextBoundedBatch()
        {
            var schedule = new NativeViewSchedule();
            var batch = new List<ulong>();
            for (ulong id = 1; id <= 1023; id++) {
                schedule.Register(id); schedule.Pending(id, WorldObjectKind.MapChange);
            }
            schedule.Register(1024); schedule.Pending(1024, WorldObjectKind.Bullet);
            schedule.Register(1025); schedule.Pending(1025, WorldObjectKind.Countermeasure);
            schedule.Collect(batch);
            CollectionAssert.AreEqual(new ulong[] { 1024, 1025 }, batch.Take(2));
            Assert.AreEqual(32, batch.Count(id => id <= 1023), "static repairs retain their independent bounded progress");
            Assert.LessOrEqual(batch.Count, NativeViewSchedule.RegularBudget + NativeViewSchedule.TransientBudget);
            Assert.AreEqual(batch.Count, batch.Distinct().Count());
        }

        [Test]
        public void FailedNativeBirthsKeepPriority_ButCannotStarveRegularRecovery()
        {
            var schedule = new NativeViewSchedule();
            var batch = new List<ulong>();
            var repaired = new HashSet<ulong>();
            for (ulong id = 1; id <= 1023; id++) schedule.Register(id);
            for (ulong id = 1024; id < 1064; id++) {
                schedule.Register(id); schedule.Pending(id, WorldObjectKind.Bomblet);
            }
            for (int frame = 0; frame < 35; frame++) {
                schedule.Collect(batch);
                Assert.LessOrEqual(batch.Count, 48);
                Assert.AreEqual(batch.Count, batch.Distinct().Count());
                foreach (ulong id in batch) {
                    if (id <= 1023) repaired.Add(id);
                    else schedule.Pending(id, WorldObjectKind.Bomblet); // dependency still missing; receipt is not success
                }
            }
            Assert.AreEqual(1023, repaired.Count);
            schedule.Collect(batch);
            Assert.IsTrue(batch.Take(NativeViewSchedule.TransientBudget).All(id => id >= 1024));
        }

        [Test]
        public void DuplicateUpdatesCoalesce_AndRemovedOrPreviousMatchBirthsCannotRun()
        {
            var schedule = new NativeViewSchedule();
            var batch = new List<ulong>();
            schedule.Register(1); schedule.Register(2);
            for (int i = 0; i < 100; i++) schedule.Pending(1, WorldObjectKind.Munition);
            schedule.Pending(2, WorldObjectKind.Countermeasure);
            schedule.Remove(1);
            schedule.Collect(batch);
            CollectionAssert.AreEqual(new ulong[] { 2 }, batch);
            schedule.Pending(2, WorldObjectKind.Countermeasure);
            schedule.Clear();
            schedule.Register(1);
            schedule.Collect(batch);
            CollectionAssert.AreEqual(new ulong[] { 1 }, batch);
        }

        [Test]
        public void PlayerAircraftPosesAreAppliedEveryFrame_DespiteManyMovingCampaignVehicles()
        {
            var schedule = new NativeViewSchedule();
            var batch = new List<ulong>();
            for (ulong id = 1; id <= 104; id++) schedule.Register(id);
            var vehiclesApplied = new HashSet<ulong>();
            for (int frame = 0; frame < 20; frame++)
            {
                for (ulong id = 1; id <= 100; id++) schedule.Changed(id, WorldObjectKind.Vehicle);
                for (ulong id = 101; id <= 104; id++) schedule.Changed(id, WorldObjectKind.Aircraft);
                schedule.Collect(batch);
                CollectionAssert.IsSubsetOf(new ulong[] { 101, 102, 103, 104 }, batch,
                    "each remote player's newest pose must not wait behind vehicle updates");
                Assert.GreaterOrEqual(batch.Count(id => id <= 100), NativeViewSchedule.ChangedBudget);
                foreach (ulong id in batch.Where(id => id <= 100)) vehiclesApplied.Add(id);
                Assert.LessOrEqual(batch.Count, NativeViewSchedule.RegularBudget + NativeViewSchedule.TransientBudget);
            }
            Assert.AreEqual(100, vehiclesApplied.Count, "vehicle updates still progress with their own budget");
        }

        [Test]
        public void HeavyActorsStayOnRegularBudget_TransientBurstRemainsBounded()
        {
            var schedule = new NativeViewSchedule();
            var batch = new List<ulong>();
            for (ulong id = 1; id <= 100; id++) {
                schedule.Register(id); schedule.Pending(id, WorldObjectKind.Aircraft);
            }
            for (ulong id = 101; id <= 200; id++) {
                schedule.Register(id); schedule.Pending(id, WorldObjectKind.Bullet);
            }
            schedule.Collect(batch);
            Assert.AreEqual(16, batch.Count(id => id > 100));
            Assert.AreEqual(32, batch.Count(id => id <= 100));
            // Both candidate sets go through one production application loop,
            // retaining the existing shared one-heavy-materialization counter.
            Assert.AreEqual(48, batch.Count);
        }
    }
}
