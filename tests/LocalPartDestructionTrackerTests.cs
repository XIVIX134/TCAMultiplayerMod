using NUnit.Framework;
using TCAMultiplayer.Combat;

namespace TCAMultiplayer.Tests
{
    /// <summary>
    /// Tests for the pure part-destruction bookkeeping used by DamageSyncSystem:
    /// per-life broadcast dedupe and local-part membership by instance id.
    /// </summary>
    [TestFixture]
    public class LocalPartDestructionTrackerTests
    {
        [Test]
        public void TryMarkReported_FirstReport_ReturnsTrue()
        {
            var tracker = new LocalPartDestructionTracker();
            Assert.IsTrue(tracker.TryMarkReported("LeftWing"));
        }

        [Test]
        public void TryMarkReported_DuplicateReport_ReturnsFalse()
        {
            var tracker = new LocalPartDestructionTracker();
            Assert.IsTrue(tracker.TryMarkReported("LeftWing"));
            // Both the WingDamage event and the Damageable fallback fire for
            // one loss — the second report must be suppressed.
            Assert.IsFalse(tracker.TryMarkReported("LeftWing"));
        }

        [Test]
        public void TryMarkReported_DifferentParts_EachReportedOnce()
        {
            var tracker = new LocalPartDestructionTracker();
            Assert.IsTrue(tracker.TryMarkReported("LeftWing"));
            Assert.IsTrue(tracker.TryMarkReported("RightWing"));
            Assert.IsFalse(tracker.TryMarkReported("RightWing"));
        }

        [Test]
        public void TryMarkReported_NullOrEmpty_ReturnsFalse()
        {
            var tracker = new LocalPartDestructionTracker();
            Assert.IsFalse(tracker.TryMarkReported(null));
            Assert.IsFalse(tracker.TryMarkReported(""));
        }

        [Test]
        public void TryMarkReported_IsCaseSensitive()
        {
            // Part names come from GameObject names, which are exact strings.
            var tracker = new LocalPartDestructionTracker();
            Assert.IsTrue(tracker.TryMarkReported("LeftWing"));
            Assert.IsTrue(tracker.TryMarkReported("leftwing"));
        }

        [Test]
        public void TryMarkReported_SameId_SecondReportSuppressed()
        {
            var tracker = new LocalPartDestructionTracker();
            // Wing event and Damageable fallback both fire for one loss and
            // see the same GameObject, hence the same instance id.
            Assert.IsTrue(tracker.TryMarkReported("LeftWing", 1001));
            Assert.IsFalse(tracker.TryMarkReported("LeftWing", 1001));
        }

        [Test]
        public void TryMarkReported_DuplicateNames_DistinctIds_EachReported()
        {
            var tracker = new LocalPartDestructionTracker();
            // Two parts sharing a GameObject name (e.g. twin pylons) must
            // each be able to report their own loss.
            Assert.IsTrue(tracker.TryMarkReported("Pylon", 1001));
            Assert.IsTrue(tracker.TryMarkReported("Pylon", 1002));
            Assert.IsFalse(tracker.TryMarkReported("Pylon", 1002));
        }

        [Test]
        public void TryMarkReported_ZeroId_DegradesToNameDedupe()
        {
            var tracker = new LocalPartDestructionTracker();
            // id 0 = "unresolved" (part destroyed mid-callback): once-per-name.
            Assert.IsTrue(tracker.TryMarkReported("LeftWing", 0));
            Assert.IsFalse(tracker.TryMarkReported("LeftWing", 0));
        }

        [Test]
        public void TryMarkReported_IdReportThenZeroIdSameName_Suppressed()
        {
            var tracker = new LocalPartDestructionTracker();
            // A real-id report also marks the name so a later degraded (id 0)
            // report of the same loss stays deduped.
            Assert.IsTrue(tracker.TryMarkReported("LeftWing", 1001));
            Assert.IsFalse(tracker.TryMarkReported("LeftWing", 0));
        }

        [Test]
        public void TryMarkReported_NullOrEmpty_WithId_ReturnsFalse()
        {
            var tracker = new LocalPartDestructionTracker();
            Assert.IsFalse(tracker.TryMarkReported(null, 1001));
            Assert.IsFalse(tracker.TryMarkReported("", 1001));
        }

        [Test]
        public void RegisterLocalPart_MembershipByInstanceId()
        {
            var tracker = new LocalPartDestructionTracker();
            tracker.RegisterLocalPart(1001);
            tracker.RegisterLocalPart(1002);

            Assert.IsTrue(tracker.IsRegisteredLocalPart(1001));
            Assert.IsTrue(tracker.IsRegisteredLocalPart(1002));
            Assert.IsFalse(tracker.IsRegisteredLocalPart(9999));
            Assert.AreEqual(2, tracker.RegisteredPartCount);
        }

        [Test]
        public void RegisterLocalPart_DuplicateId_CountedOnce()
        {
            var tracker = new LocalPartDestructionTracker();
            tracker.RegisterLocalPart(1001);
            tracker.RegisterLocalPart(1001);
            Assert.AreEqual(1, tracker.RegisteredPartCount);
        }

        [Test]
        public void Reset_ClearsReportedAndRegistered()
        {
            var tracker = new LocalPartDestructionTracker();
            tracker.RegisterLocalPart(1001);
            Assert.IsTrue(tracker.TryMarkReported("LeftWing"));
            Assert.IsTrue(tracker.TryMarkReported("RightWing", 2001));

            tracker.Reset(); // respawn / aircraft change / runway repair

            Assert.IsFalse(tracker.IsRegisteredLocalPart(1001));
            Assert.AreEqual(0, tracker.RegisteredPartCount);
            // Same parts must be reportable again on the new life (by name
            // and by id — a repaired part keeps its instance id).
            Assert.IsTrue(tracker.TryMarkReported("LeftWing"));
            Assert.IsTrue(tracker.TryMarkReported("RightWing", 2001));
        }
    }
}
