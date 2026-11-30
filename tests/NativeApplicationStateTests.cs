using NUnit.Framework;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    public class NativeApplicationStateTests
    {
        [Test]
        public void ReadbackFailureClearsReadinessAndPersistsAcrossNewerRecords()
        {
            var receipt = new NativeApplicationState();
            receipt.Complete(1, true, false, false, 1);
            Assert.IsTrue(receipt.IsVerified(1));
            Assert.IsFalse(receipt.IsVerified(2));
            receipt.Complete(2, false, false, false, 2);
            receipt.Complete(3, false, false, false, 20);
            Assert.AreEqual(2, receipt.FailureSince);
            Assert.AreEqual(0, receipt.VerifiedVersion);
            Assert.IsFalse(receipt.IsVerified(1));
            Assert.IsFalse(receipt.IsVerified(3));
            receipt.Complete(3, true, false, false, 21);
            Assert.IsTrue(receipt.IsVerified(3));
            Assert.AreEqual(-1, receipt.FailureSince);
        }

        [Test]
        public void PredictionDeferralIsNotSuccessOrAPermanentNativeFailure()
        {
            var receipt = new NativeApplicationState();
            receipt.Complete(7, true, true, false, 0);
            Assert.IsTrue(receipt.Deferred);
            Assert.IsFalse(receipt.IsVerified(7));
            Assert.AreEqual(-1, receipt.FailureSince);
            Assert.IsFalse(receipt.ShouldAttempt(8, .05));
            Assert.IsTrue(receipt.ShouldAttempt(8, .11));
            receipt.Complete(8, true, false, false, .11);
            Assert.IsTrue(receipt.IsVerified(8));
        }

        [Test]
        public void StableAuditsAreRateLimitedWhileNewVersionsCanApply()
        {
            var receipt = new NativeApplicationState();
            Assert.IsTrue(receipt.ShouldAttempt(1, 0));
            receipt.Complete(1, true, false, false, 0);
            Assert.IsFalse(receipt.ShouldAttempt(1, .5));
            Assert.IsTrue(receipt.ShouldAttempt(2, .5));
            Assert.IsTrue(receipt.ShouldAttempt(1, 1));
            receipt.Invalidate();
            Assert.IsFalse(receipt.IsVerified(1));
            Assert.IsTrue(receipt.ShouldAttempt(1, .6));
        }

        [Test]
        public void OnePersistentMismatchCountsOneRepairAfterActualSuccess()
        {
            var receipt = new NativeApplicationState();
            receipt.Complete(1, true, false, false, 0);
            receipt.Complete(1, false, false, true, 1);
            receipt.Complete(1, false, false, true, 2);
            Assert.AreEqual(1, receipt.Mismatches);
            Assert.AreEqual(0, receipt.Repairs);
            receipt.Complete(1, true, false, false, 3);
            Assert.AreEqual(1, receipt.Repairs);
            receipt.Complete(1, true, false, false, 4);
            Assert.AreEqual(1, receipt.Repairs);
            receipt.Complete(1, true, false, true, 5);
            Assert.AreEqual(2, receipt.Mismatches);
            Assert.AreEqual(2, receipt.Repairs);
        }

        [TestCase((byte)WorldInputKind.GunShot)]
        [TestCase((byte)WorldInputKind.Countermeasure)]
        [TestCase((byte)WorldInputKind.MunitionRelease)]
        public void ConfirmationBeforeActorBirthBlocksOldBudgetUntilCoveringSnapshot(byte kindValue)
        {
            var kind = (WorldInputKind)kindValue;
            var scope = new WorldScope(4, 8);
            var coverage = new NativeInputCoverage();
            coverage.Observe(scope, 9, 2, kind, 20);
            var state = new WorldActorState { LoadoutEpoch = 2 };
            Assert.IsFalse(coverage.Satisfied(scope, 9, state));
            state.GunInputSequence = state.CountermeasureInputSequence = state.ReleaseInputSequence = 19;
            Assert.IsFalse(coverage.Satisfied(scope, 9, state));
            if (kind == WorldInputKind.GunShot) state.GunInputSequence = 20;
            if (kind == WorldInputKind.Countermeasure) state.CountermeasureInputSequence = 20;
            if (kind == WorldInputKind.MunitionRelease) state.ReleaseInputSequence = 20;
            Assert.IsTrue(coverage.Satisfied(scope, 9, state));
            coverage.Observe(scope, 9, 2, kind, 19);
            Assert.IsTrue(coverage.Satisfied(scope, 9, state), "old confirmation cannot rewind the prerequisite");
        }

        [Test]
        public void PreviousLifeEpochAndMatchRequirementsCannotBlockNewAircraft()
        {
            var scope = new WorldScope(4, 8);
            var coverage = new NativeInputCoverage();
            coverage.Observe(scope, 9, 2, WorldInputKind.GunShot, 20);
            Assert.IsTrue(coverage.Satisfied(scope, 10, new WorldActorState { LoadoutEpoch = 2 }));
            Assert.IsTrue(coverage.Satisfied(scope, 9, new WorldActorState { LoadoutEpoch = 3 }));
            Assert.IsTrue(coverage.Satisfied(new WorldScope(4, 9), 9, new WorldActorState { LoadoutEpoch = 2 }));
            coverage.Reset();
            Assert.IsTrue(coverage.Satisfied(scope, 9, new WorldActorState { LoadoutEpoch = 2 }));
        }

        [TestCase(1u, 0u, false)]
        [TestCase(0u, 1u, false)]
        [TestCase(9u, 9u, true)]
        [TestCase(10u, 9u, false)]
        [TestCase(uint.MaxValue, 1u, true)]
        [TestCase(1u, uint.MaxValue, false)]
        public void InputCoverageUsesWrapSafeSequenceOrdering(uint request, uint covered, bool expected)
            => Assert.AreEqual(expected, NativeInputCoverage.Covers(request, covered));

        [Test]
        public void CoverageSurvivesActorSerializationWithoutChangingBudgets()
        {
            var actor = new WorldActorState { Alive = true, LoadoutEpoch = 2,
                Motion = new AircraftStatePacket { PlayerId = 2, RotW = 1 },
                GunAmmo = 13, Flares = 7, Chaff = 8,
                GunInputSequence = 90, CountermeasureInputSequence = 21, ReleaseInputSequence = 10 };
            var copy = WorldActorState.Deserialize(actor.Serialize());
            Assert.NotNull(copy);
            Assert.AreEqual(90, copy.GunInputSequence);
            Assert.AreEqual(21, copy.CountermeasureInputSequence);
            Assert.AreEqual(10, copy.ReleaseInputSequence);
            Assert.AreEqual(13, copy.GunAmmo); Assert.AreEqual(7, copy.Flares); Assert.AreEqual(8, copy.Chaff);
        }
    }
}
